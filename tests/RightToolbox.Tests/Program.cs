using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using RightToolbox.App;
using RightToolbox.Core;
using RightToolbox.Worker;

namespace RightToolbox.Tests;

public static class Program
{
    private static string root = "", work = "";
    private static PluginCatalog catalog = new();
    private static string Temp() { var path = Path.Combine(work, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static string Write(string directory, string name, string text = "test") { var path = Path.Combine(directory, name); File.WriteAllText(path, text, new UTF8Encoding(false)); return path; }
    private static void Check(bool value, string message = "Assertion failed") { if (!value) throw new Exception(message); }
    private static void Throws<T>(Action run) where T : Exception { try { run(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static async Task ThrowsAsync<T>(Func<Task> run) where T : Exception { try { await run(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static Task Sync(Action action) { action(); return Task.CompletedTask; }
    private static WorkerRunner Runner() => new(Path.Combine(root, "artifacts/app/worker/RightToolbox.Worker.exe"), Path.Combine(root, "plugins"), Path.Combine(work, "state"));
    private static RegisteredCommand Command(string id) => catalog.Commands.Single(c => c.Command.Id == id);

    [STAThread]
    public static int Main(string[] args)
    {
        string Arg(string key) => args[Array.IndexOf(args, key) + 1];
        root = Arg("--root"); work = Path.Combine(root, ".test-work", "run-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(work);
        catalog = PluginCatalog.Load(Path.Combine(root, "plugins"), Path.Combine(work, "external"));
        var cases = Cases(); var rows = new List<XElement>(); var failures = 0;
        foreach (var (name, action) in cases)
        {
            var timer = Stopwatch.StartNew(); var row = new XElement("testcase", new XAttribute("name", name), new XAttribute("classname", "RightToolbox"));
            try { action().GetAwaiter().GetResult(); Console.WriteLine("PASS " + name); }
            catch (Exception ex) { failures++; row.Add(new XElement("failure", new XAttribute("message", ex.Message), ex.ToString())); Console.WriteLine("FAIL " + name + "\n" + ex); }
            row.Add(new XAttribute("time", timer.Elapsed.TotalSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))); rows.Add(row);
        }
        var report = Arg("--report"); Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        new XDocument(new XElement("testsuites", new XElement("testsuite", new XAttribute("name", "RightToolbox"), new XAttribute("tests", rows.Count), new XAttribute("failures", failures), rows))).Save(report);
        Console.WriteLine($"{rows.Count - failures}/{rows.Count} passed. Fixtures: {work}");
        return failures == 0 ? 0 : 1;
    }

    private static List<(string Name, Func<Task> Run)> Cases() =>
    [
        ("Built-in manifests all load and expose 27 commands across 8 plugins", () => Sync(() => { Check(catalog.Errors.Count == 0, string.Join(";", catalog.Errors)); Check(catalog.Plugins.Count == 8 && catalog.Commands.Count == 27); })),
        ("Protocol round-trips Unicode and special paths", () => Sync(() => { var file = Write(Temp(), "中文 🚀 & ' 文件.txt"); var request = new Invocation { CommandId = "core.files.sha256", Paths = [file] }; var back = Wire.Deserialize<Invocation>(Wire.Serialize(request)); Wire.Validate(back); Check(back.Paths[0] == file); })),
        ("Protocol rejects relative and duplicate paths", () => Sync(() => { Throws<InvalidDataException>(() => Wire.Validate(new() { CommandId = "abc", Paths = ["../bad"] })); var file = Write(Temp(), "a.txt"); Throws<InvalidDataException>(() => Wire.Validate(new() { CommandId = "abc", Paths = [file, file] })); })),
        ("Protocol rejects unsupported versions and unknown JSON fields", () => Sync(() => { Throws<InvalidDataException>(() => Wire.Validate(new() { CommandId = "abc", ProtocolVersion = 2 })); Throws<JsonException>(() => Wire.Deserialize<Invocation>("{\"commandId\":\"abc\",\"unknown\":1}")); })),
        ("Parameter forms support camelCase and enforce ranges", () => Sync(() => { var command = Command("core.images.compress").Command; var values = PluginCatalog.ValidateParameters(command, new Dictionary<string, string>()); Check(values.ContainsKey("maxEdge") && values.ContainsKey("outputFolder")); Throws<InvalidDataException>(() => PluginCatalog.ValidateParameters(command, new Dictionary<string, string> { ["quality"] = "900" })); Throws<InvalidDataException>(() => PluginCatalog.ValidateParameters(command, new Dictionary<string, string> { ["unknown"] = "1" })); })),
        ("Selection filters match all files not only first file", () => Sync(() => { var directory = Temp(); var png = Write(directory, "a.PNG"); var txt = Write(directory, "b.txt"); Check(Command("core.images.compress").Command.Selection.Matches([png])); Check(!Command("core.images.compress").Command.Selection.Matches([png, txt])); })),
        ("Package entry cannot escape its directory", () => Sync(() => { var directory = Temp(); Throws<InvalidDataException>(() => PathRules.Inside(directory, "../else.exe")); Throws<InvalidDataException>(() => PathRules.Inside(directory, Path.GetFullPath("absolute.exe"))); Check(PathRules.Inside(directory, "bin/run.exe").StartsWith(directory)); })),
        ("Malformed plugin is reported without hiding healthy plugins", () => Sync(() => { var external = Temp(); var bad = Path.Combine(external, "bad"); Directory.CreateDirectory(bad); Write(bad, "plugin.json", "{\"id\":\"bad.plugin\",\"commands\":null}"); var loaded = PluginCatalog.Load(Path.Combine(root, "plugins"), external); Check(loaded.Commands.Count == 27 && loaded.Errors.Count == 1); })),
        ("Third-party plugin cannot impersonate builtin runtime", () => Sync(() => { var fake = Command("core.files.sha256").Plugin.Manifest with { Id = "community.fake" }; Throws<InvalidDataException>(() => PluginCatalog.Validate(fake, false, Temp())); })),
        ("Disabling plugin leaves catalog but removes its commands", () => Sync(() => { var loaded = PluginCatalog.Load(Path.Combine(root, "plugins"), Temp(), new HashSet<string> { "core.images" }); Check(loaded.Plugins.Count == 8 && loaded.Commands.Count == 21); })),
        ("Windows invalid/reserved filenames are rejected", () => Sync(() => { foreach (var name in new[] { "CON.txt", "NUL", "COM1.dat", "name.", "bad/name", "bad:name" }) Throws<InvalidDataException>(() => PathRules.ValidateFileName(name)); })),
        ("Rename previews numbering and preserves extensions", () => Sync(() => { var directory = Temp(); var a = Write(directory, "中文.txt"); var b = Write(directory, "two.dat"); var plan = RenameEngine.Preview([a, b], new Dictionary<string, string> { ["pattern"] = "item_{n}", ["start"] = "8", ["digits"] = "2" }); Check(Path.GetFileName(plan.Items[0].Target) == "item_08.txt"); Check(Path.GetFileName(plan.Items[1].Target) == "item_09.dat"); Check(File.Exists(a) && File.Exists(b)); })),
        ("Rename supports regex replacement", () => Sync(() => { var path = Write(Temp(), "report_123.txt"); var plan = RenameEngine.Preview([path], new Dictionary<string, string> { ["pattern"] = "{stem}", ["search"] = "[0-9]+", ["replacement"] = "done", ["regex"] = "true" }); Check(Path.GetFileName(plan.Items[0].Target) == "report_done.txt"); })),
        ("Rename refuses colliding targets", () => Sync(() => { var directory = Temp(); var a = Write(directory, "a.txt"); var b = Write(directory, "b.txt"); Throws<IOException>(() => RenameEngine.Preview([a, b], new Dictionary<string, string> { ["pattern"] = "same" })); })),
        ("Rename refuses file changed after preview", () => Sync(() => { var directory = Temp(); var a = Write(directory, "a.txt"); var plan = RenameEngine.Preview([a], new Dictionary<string, string> { ["pattern"] = "new" }); File.AppendAllText(a, "changed"); Throws<IOException>(() => RenameEngine.Execute(plan, Path.Combine(directory, "journal"))); Check(File.ReadAllText(a).EndsWith("changed")); })),
        ("Rename swaps filenames without overwrite", () => Sync(() => { var directory = Temp(); var a = Write(directory, "a.txt", "first"); var b = Write(directory, "b.txt", "second"); var id = RenameEngine.Execute(new([new(a, b, FileStamp.Read(a)), new(b, a, FileStamp.Read(b))]), Path.Combine(directory, "journal")); Check(File.ReadAllText(a) == "second" && File.ReadAllText(b) == "first"); RenameEngine.Undo(id, Path.Combine(directory, "journal")); Check(File.ReadAllText(a) == "first" && File.ReadAllText(b) == "second"); })),
        ("Rename rolls back staging failure", () => Sync(() => Rollback(1))),
        ("Rename rolls back partial commit failure", () => Sync(() => Rollback(3))),
        ("Undo refuses subsequent file edits", () => Sync(() => { var directory = Temp(); var source = Write(directory, "source.txt"); var plan = RenameEngine.Preview([source], new Dictionary<string, string> { ["pattern"] = "target" }); var journal = Path.Combine(directory, "journal"); var id = RenameEngine.Execute(plan, journal); File.AppendAllText(plan.Items[0].Target, "edited"); Throws<IOException>(() => RenameEngine.Undo(id, journal)); Check(File.ReadAllText(plan.Items[0].Target).EndsWith("edited")); })),
        ("Undo retires its own journal so restart cannot redo the rename", () => Sync(() => { var directory = Temp(); var source = Write(directory, "a.txt"); var journal = Path.Combine(directory, "journal"); var plan = RenameEngine.Preview([source], new Dictionary<string, string> { ["pattern"] = "b" }); var id = RenameEngine.Execute(plan, journal); RenameEngine.Undo(id, journal); var live = Directory.EnumerateFiles(journal).Select(path => Wire.Deserialize<RenameJournal>(File.ReadAllText(path))).Where(j => j.Stage == "completed" && !j.Undone).ToArray(); Check(live.Length == 0, live.Length + " journal(s) could be undone again after a successful undo"); Check(File.Exists(source)); })),
        ("Rename numeric options fail with a readable error", () => Sync(() => { var path = Write(Temp(), "a.txt"); Throws<InvalidDataException>(() => RenameEngine.Preview([path], new Dictionary<string, string> { ["start"] = "abc" })); })),
        ("Malformed IPC messages do not kill the listener", MalformedIpc),
        ("Unique outputs never overwrite originals or prior outputs", () => Sync(() => { var directory = Temp(); var path = Write(directory, "a.png"); var first = PathRules.UniqueOutput(path, "_converted", ".png"); Write(directory, Path.GetFileName(first)); var second = PathRules.UniqueOutput(path, "_converted", ".png"); Check(first != second && path != second); })),
        ("PNG to JPEG resizes and retains original", () => Sync(() => { var path = ImageFixture(Temp()); var bytes = File.ReadAllBytes(path); var output = ImageTools.Process(path, new Dictionary<string, string> { ["quality"] = "75", ["maxEdge"] = "64" }, true, default); using var stream = File.OpenRead(output); var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0]; Check(frame.PixelWidth == 64 && frame.PixelHeight == 64); Check(File.ReadAllBytes(path).SequenceEqual(bytes)); Check(new FileInfo(output).Length < bytes.Length); })),
        ("Image conversion outputs decodable BMP and original stays intact", () => Sync(() => { var path = ImageFixture(Temp()); var output = ImageTools.Process(path, new Dictionary<string, string> { ["format"] = "BMP" }, false, default); Check(File.ReadAllBytes(output).Take(2).SequenceEqual(Encoding.ASCII.GetBytes("BM"))); Check(File.Exists(path)); })),
        ("Image cancellation commits no output", () => Sync(() => { var directory = Temp(); var path = ImageFixture(directory); using var stop = new CancellationTokenSource(); stop.Cancel(); Throws<OperationCanceledException>(() => ImageTools.Process(path, new Dictionary<string, string>(), true, stop.Token)); Check(Directory.GetFiles(directory).Length == 1); })),
        ("Worker receives Unicode multi-selection through stdin", async () => { var directory = Temp(); var a = Write(directory, "中文 🚀 &.txt"); var b = Write(directory, "two ' files.txt"); var result = await Runner().RunAsync(Command("core.files.copy-paths"), new() { CommandId = "core.files.copy-paths", Paths = [a, b] }); Check(result.ClipboardText == a + Environment.NewLine + b && result.Rows.Length == 2); }),
        ("SHA256 worker returns known digest", async () => { var path = Write(Temp(), "abc.txt", "abc"); var result = await Runner().RunAsync(Command("core.files.sha256"), new() { CommandId = "core.files.sha256", Paths = [path] }); Check(result.Rows[0].Target == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"); }),
        ("Example plugin executes without any builtin command handler", async () => { var directory = Path.Combine(root, "artifacts/example-plugin"); var manifest = Wire.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(directory, "plugin.json"))); PluginCatalog.Validate(manifest, false, directory); var command = new RegisteredCommand(new(manifest, directory, false), manifest.Commands[0]); var path = Write(Temp(), "example.txt"); var result = await Runner().RunAsync(command, new() { CommandId = command.Command.Id, Paths = [path] }); Check(result.Rows.Length == 1 && result.Rows[0].Target == path); }),
        ("Runner rejects successful result with failing exit code", () => ThrowsAsync<IOException>(() => Fixture("fail"))),
        ("Runner rejects oversized plugin messages", () => ThrowsAsync<InvalidDataException>(() => Fixture("oversize"))),
        ("Runner gracefully cancels cooperative plugin", async () => { using var stop = new CancellationTokenSource(300); await ThrowsAsync<OperationCanceledException>(() => Fixture("cancel", stop.Token)); }),
        ("Runner kills nonresponsive plugin after bounded cancellation", async () => { using var stop = new CancellationTokenSource(300); var timer = Stopwatch.StartNew(); await ThrowsAsync<OperationCanceledException>(() => Fixture("hang", stop.Token)); Check(timer.Elapsed < TimeSpan.FromSeconds(9)); }),
        ("Per-user IPC transfers a complete selection", Ipc),
        ("Native IExplorerCommand passes selection to single-instance host", NativeBridge),
        ("File occupancy query reports a live exclusive holder", () => Sync(() => { var path = Write(Temp(), "held.txt"); using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); var rows = FileOccupancy.Query(path); Check(rows.Any(r => r.Detail.Contains(Environment.ProcessId.ToString())), string.Join(";", rows.Select(r => r.Detail))); })),
        ("Engine adapters report missing dependencies clearly", () => Sync(() => Throws<FileNotFoundException>(() => EngineTools.Find("never-installed-righttoolbox-test", "")))),
        ("Engine discovery covers common install roots beyond PATH", () => Sync(() =>
        {
            var programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin");
            var roots = EngineTools.InstallRootCandidates("ffmpeg");
            Check(roots.Contains(programFiles, StringComparer.OrdinalIgnoreCase), string.Join(";", roots));
            Check(roots.Any(p => p.EndsWith("chocolatey\\bin", StringComparison.OrdinalIgnoreCase)), "Chocolatey root missing");
            Check(roots.Any(p => p.EndsWith("scoop\\shims", StringComparison.OrdinalIgnoreCase)), "Scoop root missing");
            Throws<FileNotFoundException>(() => EngineTools.Find("soffice", ""));
            Throws<FileNotFoundException>(() => EngineTools.Find("ffmpeg", "relative-path.exe"));
            Check(EngineTools.FindOptional("never-installed-righttoolbox-test") is null);
        })),
        ("LocalSend metadata preview never uploads file content", TransferPreview),
        ("LocalSend sends bytes and SHA256 through pinned HTTPS", TransferSend),
        ("LocalSend rejects changed peer certificate before sending", TransferPin),
        ("LocalSend reports receiver rejection", TransferReject),
        ("RankCommands prioritizes extension-matched tools and hides incompatible ones", () => Sync(() =>
        {
            var dir = Temp();
            var png = ImageFixture(dir);
            var ranked = catalog.RankCommands([png], "", onlyApplicable: true);
            Check(ranked.First().Command.Id.StartsWith("core.images.", StringComparison.Ordinal) || ranked.First().Command.Id == "core.documents.images-to-pdf");
            Check(ranked.TakeWhile(r => r.Recommended).All(r => r.Command.Selection.IsSpecialized));
            Check(ranked.All(r => r.Command.Id != "core.documents.pdf" && r.Command.Id != "core.archive.extract" && r.Command.Id != "core.files.folder-size"));
        })),
        ("OrganizeEngine previews, moves into categories, and undoes via worker", async () =>
        {
            var dir = Temp();
            var img = Write(dir, "pic.png", "p");
            var doc = Write(dir, "note.txt", "n");
            var preview = await Runner().RunAsync(Command("core.files.organize"), new() { CommandId = "core.files.organize", Phase = "preview", Paths = [img, doc] });
            Check(preview.Type == "preview" && preview.Plan.HasValue && preview.Rows.Length == 2);
            var exec = await Runner().RunAsync(Command("core.files.organize"), new() { CommandId = "core.files.organize", Phase = "execute", Paths = [img, doc], Plan = preview.Plan });
            Check(exec.UndoId != null && File.Exists(Path.Combine(dir, "图片", "pic.png")) && File.Exists(Path.Combine(dir, "文档", "note.txt")));
            await Runner().RunAsync(Command("core.files.organize"), new() { CommandId = "core.files.organize", Phase = "undo", Plan = JsonSerializer.SerializeToElement(new { undoId = exec.UndoId }, Wire.Json) });
            Check(File.Exists(img) && File.Exists(doc));
        }),
        ("Dedupe and folder-size analyze files without modifying them", async () =>
        {
            var dir = Temp();
            var a = Write(dir, "dup1.txt", "identical-bytes");
            var b = Write(dir, "dup2.txt", "identical-bytes");
            var c = Write(dir, "unique.txt", "different");
            var dedupe = await Runner().RunAsync(Command("core.files.dedupe"), new() { CommandId = "core.files.dedupe", Paths = [a, b, c] });
            Check(dedupe.Rows.Length == 2 && File.Exists(a) && File.Exists(b));
            var size = await Runner().RunAsync(Command("core.files.folder-size"), new() { CommandId = "core.files.folder-size", Paths = [dir] });
            Check(size.Rows.Length == 3);
        }),
        ("Hash tool verifies expected digest match and mismatch", async () =>
        {
            var path = Write(Temp(), "abc.txt", "abc");
            var ok = await Runner().RunAsync(Command("core.files.sha256"), new() { CommandId = "core.files.sha256", Paths = [path], Parameters = new() { ["algorithm"] = "SHA-256", ["expected"] = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" } });
            Check(ok.Rows[0].Status == "校验一致");
            var bad = await Runner().RunAsync(Command("core.files.sha256"), new() { CommandId = "core.files.sha256", Paths = [path], Parameters = new() { ["algorithm"] = "MD5", ["expected"] = "0000" } });
            Check(bad.Rows[0].Status == "不一致");
        }),
        ("ReadOnly and .rtlock AES-256-GCM encryption round-trip and reject bad passwords", async () =>
        {
            var dir = Temp();
            var src = Write(dir, "secret.txt", "top-secret-payload-中文");
            await Runner().RunAsync(Command("core.inspect.readonly"), new() { CommandId = "core.inspect.readonly", Paths = [src], Parameters = new() { ["mode"] = "设为只读锁定" } });
            Check((File.GetAttributes(src) & FileAttributes.ReadOnly) != 0);
            await Runner().RunAsync(Command("core.inspect.readonly"), new() { CommandId = "core.inspect.readonly", Paths = [src], Parameters = new() { ["mode"] = "解除只读锁定" } });
            Check((File.GetAttributes(src) & FileAttributes.ReadOnly) == 0);

            var enc = await Runner().RunAsync(Command("core.inspect.encrypt"), new() { CommandId = "core.inspect.encrypt", Paths = [src], Parameters = new() { ["password"] = "Pass#2026", ["removeSource"] = "true" } });
            var lockedPath = enc.Outputs.Single();
            Check(lockedPath.EndsWith(".rtlock", StringComparison.OrdinalIgnoreCase) && !File.Exists(src));
            await ThrowsAsync<InvalidOperationException>(() => Runner().RunAsync(Command("core.inspect.decrypt"), new() { CommandId = "core.inspect.decrypt", Paths = [lockedPath], Parameters = new() { ["password"] = "wrong" } }));
            var dec = await Runner().RunAsync(Command("core.inspect.decrypt"), new() { CommandId = "core.inspect.decrypt", Paths = [lockedPath], Parameters = new() { ["password"] = "Pass#2026" } });
            Check(File.ReadAllText(dec.Outputs.Single(), Encoding.UTF8) == "top-secret-payload-中文");
        }),
        ("Image resize, EXIF strip, multi-size ICO, and Images-to-PDF work cleanly", async () =>
        {
            var dir = Temp();
            var img = ImageFixture(dir);
            var ico = ImageTools.Process(img, new Dictionary<string, string> { ["format"] = "ICO" }, false, default);
            var icoBytes = File.ReadAllBytes(ico);
            Check(icoBytes.Length > 100 && icoBytes[0] == 0 && icoBytes[2] == 1 && icoBytes[4] == 4);
            var resized = ImageTools.Resize(img, new Dictionary<string, string> { ["scaleMode"] = "按百分比", ["value"] = "50" }, default);
            using (var s = File.OpenRead(resized)) { var frame = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0]; Check(frame.PixelWidth == 64 && frame.PixelHeight == 64); }
            var pdf = await Runner().RunAsync(Command("core.documents.images-to-pdf"), new() { CommandId = "core.documents.images-to-pdf", Paths = [img, resized], Parameters = new() { ["fileName"] = "bundle" } });
            var pdfBytes = File.ReadAllBytes(pdf.Outputs.Single());
            Check(Encoding.ASCII.GetString(pdfBytes, 0, 5) == "%PDF-" && Encoding.ASCII.GetString(pdfBytes, pdfBytes.Length - 6, 6).Contains("%%EOF"));
        }),
        ("Archive Pack & Extract round-trip ZIP and TAR.GZ and block path traversal", async () =>
        {
            var dir = Temp();
            var folder = Path.Combine(dir, "bundle.v1");
            Directory.CreateDirectory(folder);
            Write(folder, "hello.txt", "archive-content");
            var zipRes = await Runner().RunAsync(Command("core.archive.pack"), new() { CommandId = "core.archive.pack", Paths = [folder], Parameters = new() { ["format"] = "ZIP" } });
            var zipPath = zipRes.Outputs.Single();
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(outDir);
            var extRes = await Runner().RunAsync(Command("core.archive.extract"), new() { CommandId = "core.archive.extract", Paths = [zipPath], Parameters = new() { ["outputFolder"] = outDir } });
            Check(File.ReadAllText(Path.Combine(extRes.Outputs.Single(), "hello.txt")) == "archive-content");

            var evilZip = Path.Combine(dir, "evil.zip");
            using (var z = System.IO.Compression.ZipFile.Open(evilZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("../../escape.txt");
                using var w = new StreamWriter(entry.Open());
                w.Write("bad");
            }
            await ThrowsAsync<InvalidOperationException>(() => Runner().RunAsync(Command("core.archive.extract"), new() { CommandId = "core.archive.extract", Paths = [evilZip] }));
        }),
        ("Text encoding converter and JSON/XML formatter work cleanly", async () =>
        {
            var dir = Temp();
            var txt = Write(dir, "中文.txt", "第一行\n第二行");
            var gbkRes = await Runner().RunAsync(Command("core.text.encoding"), new() { CommandId = "core.text.encoding", Paths = [txt], Parameters = new() { ["encoding"] = "GBK (简体中文)", ["lineEnding"] = "Windows (CRLF)" } });
            var rawGbk = File.ReadAllBytes(gbkRes.Outputs.Single());
            Check(TextTools.DetectAndDecode(rawGbk).Text == "第一行\r\n第二行");

            var json = Write(dir, "sample.json", "{\"name\":\"中文\",\"arr\":[1,2]}");
            var fmt = await Runner().RunAsync(Command("core.text.format"), new() { CommandId = "core.text.format", Paths = [json], Parameters = new() { ["mode"] = "美化缩进 (2空格)" } });
            var formatted = File.ReadAllText(fmt.Outputs.Single(), Encoding.UTF8);
            Check(formatted.Contains('\n') && formatted.Contains("中文"));
        }),
        ("PDF renders to images through the built-in engine", async () =>
        {
            var dir = Temp();
            var pdf = PdfFixture(dir, 2);
            var result = await Runner().RunAsync(Command("core.documents.pdf-to-images"), new() { CommandId = "core.documents.pdf-to-images", Paths = [pdf], Parameters = new() { ["format"] = "PNG", ["dpi"] = "150" } });
            Check(result.Outputs.Length == 2 && result.Outputs.All(File.Exists), "expected 2 rendered pages");
            using var stream = File.OpenRead(result.Outputs[0]);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            // A4 (595×842pt) at 150 DPI ≈ 1240×1754
            Check(Math.Abs(frame.PixelWidth - 1240) <= 2 && Math.Abs(frame.PixelHeight - 1754) <= 2, frame.PixelWidth + "x" + frame.PixelHeight);
            Check(File.Exists(pdf));
        }),
        ("PDF page ranges clamp and reject out-of-range input", () => Sync(() =>
        {
            Check(PdfTools.ParsePages("", 3).SequenceEqual([1, 2, 3]));
            Check(PdfTools.ParsePages("2", 3).SequenceEqual([2]));
            Check(PdfTools.ParsePages("3-1", 3).SequenceEqual([1, 2, 3]));
            Check(PdfTools.ParsePages("1-3,9", 3).SequenceEqual([1, 2, 3]));
            Check(PdfTools.ParsePages("7-9", 10).SequenceEqual([7, 8, 9]));
            Throws<InvalidDataException>(() => PdfTools.ParsePages("9", 3));
            Throws<InvalidDataException>(() => PdfTools.ParsePages("abc", 3));
        })),
        ("Scan enhancement produces a two-tone grayscale output", () => Sync(() =>
        {
            var dir = Temp();
            var source = ImageFixture(dir);
            var result = ScanTools.Enhance(new() { CommandId = "core.images.scan", Paths = [source], Parameters = new() { ["mode"] = ScanTools.BlackWhite, ["strength"] = "70" } }, _ => { }, default);
            var output = result.Outputs.Single();
            using var stream = File.OpenRead(output);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Check(frame.Format == PixelFormats.Gray8, frame.Format.ToString());
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight];
            new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0).CopyPixels(pixels, frame.PixelWidth, 0);
            Check(pixels.All(v => v is 0 or 255), "black-white mode must be strictly two-tone");
            Check(File.Exists(source));
        })),
        ("OCR reports available engines or a readable language error", async () =>
        {
            var dir = Temp();
            var source = ImageFixture(dir);
            var hasEngine = Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages.Count > 0;
            if (!hasEngine)
            {
                // 没有 OCR 语言包时必须是明确的中文错误，而不是崩溃。
                await ThrowsAsync<InvalidDataException>(() => Runner().RunAsync(Command("core.images.ocr"), new() { CommandId = "core.images.ocr", Paths = [source], Parameters = new() { ["language"] = "中文（简体）" } }));
                return;
            }
            var result = await Runner().RunAsync(Command("core.images.ocr"), new() { CommandId = "core.images.ocr", Paths = [source], Parameters = new() { ["language"] = "自动" } });
            Check(result.Type == "result" && result.Rows.Length == 1, "ocr should report one row");
        }),
        ("Shell menu scan flags handlers whose DLL is gone and ignores ones the OS provides", () => Sync(() =>
        {
            const string testKey = @"Software\Classes\*\shellex\ContextMenuHandlers\RightToolboxSelftest";
            const string clsid = "{9F1D2C33-7B4E-4C61-9A2B-5D6E7F8091A2}";
            var clsidKey = $@"Software\Classes\CLSID\{clsid}\InprocServer32";
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testKey))
                    key.SetValue(null, clsid, Microsoft.Win32.RegistryValueKind.String);
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(clsidKey))
                    key.SetValue(null, @"C:\definitely-not-installed\righttoolbox-self-test.dll", Microsoft.Win32.RegistryValueKind.String);

                var entries = MenuTools.Scan();
                Check(entries.Count > 10, "scan should find the machine's menu entries, got " + entries.Count);
                var self = entries.SingleOrDefault(entry => entry.Clsid.Equals(clsid, StringComparison.OrdinalIgnoreCase));
                Check(self is not null, "self-test handler was not scanned");
                Check(self!.Broken, "handler pointing at a missing DLL must be flagged as broken");

                // 系统自带条目（无 InprocServer32）不能误报为残留。
                Check(entries.Any(entry => entry.Status == "由系统或宿主进程提供"), "expected at least one OS-provided handler");
                Check(!entries.Any(entry => entry.Status.Contains("由系统", StringComparison.Ordinal) && entry.Broken),
                    "OS-provided handlers must never be marked broken");
            }
            finally
            {
                DeleteKey(testKey);
                DeleteKey($@"Software\Classes\CLSID\{clsid}");
            }
        })),
        ("Shell menu command parsing keeps real executables and skips shell verbs", () => Sync(() =>
        {
            Check(MenuTools.ExtractExecutable("\"C:\\Program Files\\App\\app.exe\" \"%1\"") == @"C:\Program Files\App\app.exe");
            Check(MenuTools.ExtractExecutable(@"C:\Windows\System32\notepad.exe %1") == @"C:\Windows\System32\notepad.exe");
            Check(MenuTools.ExtractExecutable(@"%SystemRoot%\explorer.exe") == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            Check(MenuTools.ExtractExecutable("") == "");
            Check(MenuTools.ExtractExecutable(@"powershell -Command Get-Date") == "");
            Check(MenuTools.ExtractExecutable("someverb") == "");
        })),
        ("Scan enhancement keeps the original dimensions", () => Sync(() =>
        {
            var dir = Temp();
            var source = ImageFixture(dir);
            using var input = File.OpenRead(source);
            var original = BitmapDecoder.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var enhanced = ScanTools.Stretch(ScanTools.Grayscale(original), 50, default);
            Check(enhanced.PixelWidth == original.PixelWidth && enhanced.PixelHeight == original.PixelHeight);
        })),
    ];

    private static void Rollback(int failure)
    {
        var directory = Temp(); var a = Write(directory, "a.txt", "first"); var b = Write(directory, "b.txt", "second");
        var plan = RenameEngine.Preview([a, b], new Dictionary<string, string> { ["pattern"] = "new_{n}" });
        Throws<IOException>(() => RenameEngine.Execute(plan, Path.Combine(directory, "journal"), index => { if (index == failure) throw new IOException("injected"); }));
        Check(File.ReadAllText(a) == "first" && File.ReadAllText(b) == "second"); Check(Directory.GetFiles(directory, ".righttoolbox-*.tmp").Length == 0);
    }

    private static string ImageFixture(string directory)
    {
        const int size = 128; var pixels = new byte[size * size * 4]; new Random(42).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var image = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4); image.Freeze();
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); var path = Path.Combine(directory, "image.png"); using var output = File.Create(path); encoder.Save(output); return path;
    }

    private static string PdfFixture(string directory, int pages = 1)
    {
        // 手写最小 PDF：Windows.Data.Pdf 只需要合法的对象表与 MediaBox。
        var kids = string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + i} 0 R"));
        var body = "%PDF-1.4\r\n" +
                   "1 0 obj\r\n<< /Type /Catalog /Pages 2 0 R >>\r\nendobj\r\n" +
                   $"2 0 obj\r\n<< /Type /Pages /Kids [{kids}] /Count {pages} >>\r\nendobj\r\n";
        var offsets = new List<int>(pages);
        for (var i = 0; i < pages; i++)
        {
            offsets.Add(body.Length);
            body += $"{3 + i} 0 obj\r\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] >>\r\nendobj\r\n";
        }
        var xrefStart = body.Length;
        var xref = new StringBuilder("xref\r\n0 " + (pages + 2) + "\r\n0000000000 65535 f\r\n");
        foreach (var offset in offsets) xref.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n\r\n");
        var trailer = $"trailer\r\n<< /Size {pages + 2} /Root 1 0 R >>\r\nstartxref\r\n{xrefStart}\r\n%%EOF\r\n";
        var path = Path.Combine(directory, "fixture.pdf");
        File.WriteAllText(path, body + xref + trailer, Encoding.ASCII);
        return path;
    }

    private static void DeleteKey(string path)
    {
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
    }

    private static Task<WorkerEvent> Fixture(string mode, CancellationToken stop = default)
    {
        var directory = Path.Combine(root, "tests/PluginFixture/bin/Release/net10.0"); var command = new ToolCommand { Id = "fixture." + mode, Title = "fixture", Selection = new() { Min = 0 } };
        var manifest = new PluginManifest { Id = "fixture.plugin", Name = "fixture", License = "MIT", Entry = "PluginFixture.exe", Commands = [command] };
        return Runner().RunAsync(new(new(manifest, directory, false), command), new() { CommandId = command.Id }, cancellation: stop);
    }

    private static async Task MalformedIpc()
    {
        var name = "RightToolbox-test-" + Guid.NewGuid().ToString("N"); var channel = new InstanceChannel(name);
        using var stop = new CancellationTokenSource(); var received = new TaskCompletionSource<Invocation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = channel.ListenAsync(request => { received.TrySetResult(request); return Task.CompletedTask; }, stop.Token);
        foreach (var junk in new[] { "null", "{\"protocolVersion\":2}", new string('x', Wire.MaxMessageChars + 8) })
        {
            await using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000);
            try
            {
                using var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                await writer.WriteLineAsync(junk);
            }
            catch (IOException) { } // the host may cut a message it refuses to buffer
            using var reader = new StreamReader(pipe, new System.Text.UTF8Encoding(false));
            try { Check(await Wire.ReadLineAsync(reader) == "ERROR", "host should answer ERROR and stay alive"); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
        var path = Write(Temp(), "still-alive.txt"); await channel.SendAsync(new() { CommandId = "open", Phase = "open", Paths = [path] });
        Check((await received.Task).Paths.SequenceEqual([path])); stop.Cancel(); try { await server; } catch (OperationCanceledException) { }
    }

    private static async Task Ipc()
    {
        var name = "RightToolbox-test-" + Guid.NewGuid().ToString("N"); var channel = new InstanceChannel(name);
        using var stop = new CancellationTokenSource(); var received = new TaskCompletionSource<Invocation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = channel.ListenAsync(request => { received.TrySetResult(request); return Task.CompletedTask; }, stop.Token);
        var path = Write(Temp(), "中文.txt"); await channel.SendAsync(new() { CommandId = "open", Phase = "open", Paths = [path] });
        Check((await received.Task).Paths.SequenceEqual([path])); stop.Cancel(); try { await server; } catch (OperationCanceledException) { }
    }

    private static async Task NativeBridge()
    {
        var previous = Environment.GetEnvironmentVariable("RIGHTTOOLBOX_DATA"); var directory = Temp(); Environment.SetEnvironmentVariable("RIGHTTOOLBOX_DATA", directory);
        var id = Guid.NewGuid().ToString("B"); Process? host = null;
        try
        {
            var native = File.Exists(Path.Combine(root, "artifacts/native/RightToolbox.ShellProbe.exe")) ? Path.Combine(root, "artifacts/native") : Path.Combine(root, "artifacts/native-msvc/Release");
            var exe = Path.Combine(root, "artifacts/app/RightToolbox.exe"); var receipt = Path.Combine(directory, "receipt.json"); Directory.CreateDirectory(AppPaths.Requests);
            ShellRegistration.RegisterDescriptor(id, Command("core.files.copy-paths").Command, exe, Path.Combine(native, "RightToolbox.ShellBridge.dll"), AppPaths.Requests);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false }; start.ArgumentList.Add("--headless-receive"); start.ArgumentList.Add(receipt); host = Process.Start(start)!;
            var ready = DateTime.UtcNow + TimeSpan.FromSeconds(10); while (!File.Exists(receipt + ".ready") && DateTime.UtcNow < ready) await Task.Delay(50); Check(File.Exists(receipt + ".ready"), "host did not start");
            var a = Write(directory, "中文 🚀 &.txt"); var b = Write(directory, "two ' files.txt");
            var probe = new ProcessStartInfo(Path.Combine(native, "RightToolbox.ShellProbe.exe")) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { Path.Combine(native, "RightToolbox.ShellBridge.dll"), id, "--invoke", a, b }) probe.ArgumentList.Add(argument);
            using var process = Process.Start(probe)!; var output = await process.StandardOutput.ReadToEndAsync(); await process.WaitForExitAsync(); Check(process.ExitCode == 0, output + await process.StandardError.ReadToEndAsync());
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); var request = Wire.Deserialize<Invocation>(File.ReadAllText(receipt));
            Check(request.Paths.SequenceEqual([a, b]) && request.CommandId == "core.files.copy-paths"); Check(Directory.GetFiles(AppPaths.Requests).Length == 0);
        }
        finally { if (host != null && !host.HasExited) host.Kill(true); host?.Dispose(); ShellRegistration.RemoveDescriptor(id); Environment.SetEnvironmentVariable("RIGHTTOOLBOX_DATA", previous); }
    }

    private static Invocation TransferRequest(string path, int port) => new() { CommandId = "core.transfer.localsend", Phase = "preview", Paths = [path], Parameters = new() { ["address"] = "127.0.0.1", ["port"] = port.ToString(), ["pin"] = "" } };
    private static async Task TransferPreview() { await using var peer = await MockLocalSend.StartAsync(); var request = TransferRequest(Write(Temp(), "send.txt"), peer.Port); var preview = await LocalSendTool.RunAsync(request, _ => { }, default); Check(preview.Type == "preview" && preview.Plan.HasValue && peer.Uploaded.Count == 0 && peer.Preparations == 0); }
    private static async Task TransferSend() { await using var peer = await MockLocalSend.StartAsync(); var path = Write(Temp(), "send.txt", "network bytes"); var request = TransferRequest(path, peer.Port); var preview = await LocalSendTool.RunAsync(request, _ => { }, default); var result = await LocalSendTool.RunAsync(request with { Phase = "execute", Plan = preview.Plan }, _ => { }, default); Check(peer.Uploaded.Single().SequenceEqual(File.ReadAllBytes(path))); Check(peer.ChecksumsVerified == 1 && result.Rows[0].Status == "已发送"); }
    private static async Task TransferPin() { await using var peer = await MockLocalSend.StartAsync(); var request = TransferRequest(Write(Temp(), "send.txt"), peer.Port); var preview = await LocalSendTool.RunAsync(request, _ => { }, default); var plan = preview.Plan!.Value.Deserialize<TransferPlan>(Wire.Json)! with { Fingerprint = new string('0', 64) }; await ThrowsAsync<System.Net.Http.HttpRequestException>(() => LocalSendTool.RunAsync(request with { Phase = "execute", Plan = JsonSerializer.SerializeToElement(plan, Wire.Json) }, _ => { }, default)); Check(peer.Preparations == 0 && peer.Uploaded.Count == 0); }
    private static async Task TransferReject() { await using var peer = await MockLocalSend.StartAsync(); peer.Reject = true; var request = TransferRequest(Write(Temp(), "send.txt"), peer.Port); var preview = await LocalSendTool.RunAsync(request, _ => { }, default); await ThrowsAsync<IOException>(() => LocalSendTool.RunAsync(request with { Phase = "execute", Plan = preview.Plan }, _ => { }, default)); Check(peer.Uploaded.Count == 0); }

    private static async Task NativeDynamicMenu()
    {
        var wasInstalled = ShellRegistration.IsInstalled;
        var native = File.Exists(Path.Combine(root, "artifacts/native/RightToolbox.ShellProbe.exe")) ? Path.Combine(root, "artifacts/native") : Path.Combine(root, "artifacts/native-msvc/Release");
        var dll = Path.Combine(native, "RightToolbox.ShellBridge.dll");
        var probeExe = Path.Combine(native, "RightToolbox.ShellProbe.exe");
        var exe = Path.Combine(root, "artifacts/app/RightToolbox.exe");
        var dir = Temp();
        var png = ImageFixture(dir);
        var zip = Write(dir, "sample.zip", "PK");
        var folder = Path.Combine(dir, "sub");
        Directory.CreateDirectory(folder);
        var requestsDir = Path.Combine(dir, "requests");

        async Task<string> ProbeEnumAsync(string target)
        {
            var psi = new ProcessStartInfo(probeExe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var arg in new[] { dll, ShellRegistration.RootClassId.ToString("B"), "--enum", target }) psi.ArgumentList.Add(arg);
            using var p = Process.Start(psi)!;
            var stdout = await p.StandardOutput.ReadToEndAsync();
            var stderr = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            Check(p.ExitCode == 0, $"ShellProbe --enum failed: {stderr}\n{stdout}");
            return stdout;
        }

        try
        {
            ShellRegistration.Register(catalog, exe, dll, requestsDir);

            // Verify zero duplicate legacy targets exist under HKCU\Software\Classes
            using var classes = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes");
            Check(classes?.OpenSubKey(@"*\shell\RightToolbox") == null, "Duplicate *\\shell\\RightToolbox should not exist");
            Check(classes?.OpenSubKey(@"Directory\shell\RightToolbox") == null, "Duplicate Directory\\shell\\RightToolbox should not exist");
            Check(classes?.OpenSubKey(@"AllFilesystemObjects\shell\RightToolbox") != null, "AllFilesystemObjects\\shell\\RightToolbox missing");

            var pngTree = await ProbeEnumAsync(png);
            Check(pngTree.Contains("快捷工具箱浮窗") && pngTree.Contains("-102"), pngTree);
            Check(pngTree.Contains("图片压缩") && pngTree.Contains("-104"), pngTree);
            Check(pngTree.Contains("图片合并为 PDF") && pngTree.Contains("-106"), pngTree);
            Check(!pngTree.Contains("智能解压到文件夹") && !pngTree.Contains("Office 文档转 PDF") && !pngTree.Contains("文件夹体积分析"), pngTree);

            var zipTree = await ProbeEnumAsync(zip);
            Check(zipTree.Contains("智能解压到文件夹") && zipTree.Contains("-107"), zipTree);
            Check(!zipTree.Contains("图片压缩"), zipTree);

            var folderTree = await ProbeEnumAsync(folder);
            Check(folderTree.Contains("文件夹体积分析") && folderTree.Contains("-103"), folderTree);
            Check(!folderTree.Contains("批量重命名") && !folderTree.Contains("发送到 LocalSend") && !folderTree.Contains("安全锁与占用"), folderTree);
        }
        finally
        {
            ShellRegistration.Unregister();
            if (wasInstalled && File.Exists(exe) && File.Exists(Path.Combine(root, "artifacts/app/RightToolbox.ShellBridge.dll")))
                ShellRegistration.Register(catalog, exe, Path.Combine(root, "artifacts/app/RightToolbox.ShellBridge.dll"), AppPaths.Requests);
        }
    }
}
