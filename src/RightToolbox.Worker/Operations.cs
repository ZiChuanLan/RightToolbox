using System.Text.Json;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class Operations
{
    public static async Task<WorkerEvent> RunAsync(Invocation request, string stateDirectory,
        Action<WorkerEvent> progress, CancellationToken cancellation = default)
    {
        Wire.Validate(request);
        var journalDirectory = Path.Combine(stateDirectory, "undo");

        switch (request.CommandId)
        {
            case "core.files.copy-paths":
                return FileTools.CopyPaths(request);

            case "core.files.rename":
                if (request.Phase == "undo") return ExecuteUndo(request, journalDirectory);
                if (request.Phase == "preview")
                {
                    var plan = RenameEngine.Preview(request.Paths, request.Parameters);
                    return new WorkerEvent
                    {
                        Type = "preview",
                        Message = "请核对新名称；执行后可撤销。",
                        Plan = JsonSerializer.SerializeToElement(plan, Wire.Json),
                        Rows = plan.Items.Select(i => new ResultRow(Path.GetFileName(i.Source), Path.GetFileName(i.Target), "待确认")).ToArray()
                    };
                }
                var confirmedRename = request.Plan?.Deserialize<RenamePlan>(Wire.Json) ?? throw new InvalidDataException("请先生成重命名预览。");
                if (!confirmedRename.Items.Select(i => i.Source).SequenceEqual(request.Paths, PathRules.Comparer))
                    throw new InvalidDataException("预览与选区不一致。");
                cancellation.ThrowIfCancellationRequested();
                var renameUndo = RenameEngine.Execute(confirmedRename, journalDirectory);
                return new WorkerEvent
                {
                    Type = "result",
                    Message = $"已重命名 {confirmedRename.Items.Length} 个文件",
                    UndoId = renameUndo,
                    Outputs = confirmedRename.Items.Select(i => i.Target).ToArray(),
                    Rows = confirmedRename.Items.Select(i => new ResultRow(Path.GetFileName(i.Source), Path.GetFileName(i.Target), "已完成")).ToArray()
                };

            case "core.files.organize":
                if (request.Phase == "undo") return ExecuteUndo(request, journalDirectory);
                if (request.Phase == "preview")
                {
                    var mode = request.Parameters.GetValueOrDefault("mode", "按文件类型分组");
                    var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");
                    var plan = OrganizeEngine.Preview(request.Paths, mode, outputFolder);
                    return new WorkerEvent
                    {
                        Type = "preview",
                        Message = $"将整理 {plan.Items.Length} 个文件到分类子目录；执行后可撤销。",
                        Plan = JsonSerializer.SerializeToElement(plan, Wire.Json),
                        Rows = plan.Items.Select(i => new ResultRow(Path.GetFileName(i.Source), i.Target, "待归档", Path.GetFileName(Path.GetDirectoryName(i.Target)!))).ToArray()
                    };
                }
                var confirmedOrganize = request.Plan?.Deserialize<RenamePlan>(Wire.Json) ?? throw new InvalidDataException("请先生成归档预览。");
                cancellation.ThrowIfCancellationRequested();
                var organizeUndo = OrganizeEngine.Execute(confirmedOrganize, journalDirectory);
                return new WorkerEvent
                {
                    Type = "result",
                    Message = $"已归档整理 {confirmedOrganize.Items.Length} 个文件",
                    UndoId = organizeUndo,
                    Outputs = confirmedOrganize.Items.Select(i => i.Target).ToArray(),
                    Rows = confirmedOrganize.Items.Select(i => new ResultRow(Path.GetFileName(i.Source), i.Target, "已归档")).ToArray()
                };

            case "core.files.dedupe":
                return await FileTools.FindDuplicatesAsync(request, progress, cancellation);

            case "core.files.folder-size":
                return FileTools.AnalyzeFolderSize(request, progress, cancellation);

            case "core.files.sha256":
                return await FileTools.HashAndVerifyAsync(request, progress, cancellation);

            case "core.inspect.menu":
                return MenuTools.Inspect(request);

            case "core.inspect.lockers":
                var terminate = request.Parameters.GetValueOrDefault("terminate", "false") == "true";
                var holders = new List<ResultRow>();
                for (var index = 0; index < request.Paths.Length; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    holders.AddRange(FileOccupancy.Query(request.Paths[index], terminate));
                    progress(new WorkerEvent { Message = terminate ? "解除占用" : "查询占用者", Current = index + 1, Total = request.Paths.Length });
                }
                var released = holders.Count(h => h.Status == "已释放占用");
                var msg = terminate
                    ? (released > 0 ? $"已释放 {released} 个非系统进程占用。" : "检查完成；没有可结束的外部占用进程。")
                    : "查询完成；未结束任何进程。";
                return new WorkerEvent { Type = "result", Message = msg, Rows = holders.ToArray() };

            case "core.inspect.readonly":
                return SecurityTools.ToggleReadOnly(request);

            case "core.inspect.encrypt":
                return SecurityTools.EncryptFiles(request, progress, cancellation);

            case "core.inspect.decrypt":
                return SecurityTools.DecryptFiles(request, progress, cancellation);

            case "core.images.compress":
            case "core.images.convert":
            case "core.images.resize":
            case "core.images.strip-exif":
                var images = new List<ResultRow>();
                for (var index = 0; index < request.Paths.Length; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var source = request.Paths[index];
                    var output = request.CommandId switch
                    {
                        "core.images.resize" => ImageTools.Resize(source, request.Parameters, cancellation),
                        "core.images.strip-exif" => ImageTools.StripExif(source, request.Parameters.GetValueOrDefault("outputFolder", ""), cancellation),
                        _ => ImageTools.Process(source, request.Parameters, request.CommandId.EndsWith("compress", StringComparison.Ordinal), cancellation)
                    };
                    var before = new FileInfo(source).Length;
                    var after = new FileInfo(output).Length;
                    var verb = request.CommandId switch
                    {
                        "core.images.compress" => "已压缩",
                        "core.images.resize" => "已缩放",
                        "core.images.strip-exif" => "已清除 EXIF",
                        _ => "已生成"
                    };
                    images.Add(new ResultRow(Path.GetFileName(source), output, verb, $"{FileTools.FormatBytes(before)} → {FileTools.FormatBytes(after)}"));
                    progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
                }
                return new WorkerEvent { Type = "result", Message = $"已处理 {images.Count} 张图片，原件已保留。", Rows = images.ToArray(), Outputs = images.Select(r => r.Target).ToArray() };

            case "core.archive.pack":
                return ArchiveTools.Pack(request, progress, cancellation);

            case "core.archive.extract":
                return await ArchiveTools.ExtractAsync(request, progress, cancellation);

            case "core.text.encoding":
                return TextTools.ConvertEncoding(request, progress, cancellation);

            case "core.text.format":
                return TextTools.FormatMarkup(request, progress, cancellation);

            case "core.documents.images-to-pdf":
                return PdfTools.ImagesToPdf(request, progress, cancellation);

            case "core.documents.pdf-to-images":
                return await PdfTools.PdfToImagesAsync(request, progress, cancellation);

            case "core.images.ocr":
                return await OcrTools.RecognizeAsync(request, progress, cancellation);

            case "core.images.scan":
                return ScanTools.Enhance(request, progress, cancellation);

            case "core.documents.pdf":
                return await EngineTools.DocumentsToPdfAsync(request, progress, cancellation);

            case "core.media.compress":
                return await EngineTools.CompressVideosAsync(request, progress, cancellation);

            case "core.media.convert":
                return await EngineTools.ConvertMediaAsync(request, progress, cancellation);

            case "core.transfer.localsend":
                return await LocalSendTool.RunAsync(request, progress, cancellation);

            default:
                throw new InvalidDataException("此内置命令未实现。");
        }
    }

    private static WorkerEvent ExecuteUndo(Invocation request, string journalDirectory)
    {
        var undoId = request.Plan?.GetProperty("undoId").GetString() ?? "";
        if (!Guid.TryParseExact(undoId, "N", out _)) throw new InvalidDataException("撤销记录 ID 无效。");
        var journalPath = Path.Combine(journalDirectory, undoId + ".json");
        var journal = Wire.Deserialize<RenameJournal>(File.ReadAllText(journalPath));
        if (string.Equals(journal.Kind, "organize", StringComparison.Ordinal))
        {
            OrganizeEngine.Undo(undoId, journalDirectory);
            return new WorkerEvent { Type = "result", Message = "已撤销归档整理" };
        }
        RenameEngine.Undo(undoId, journalDirectory);
        return new WorkerEvent { Type = "result", Message = "已撤销重命名" };
    }
}
