using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public sealed record TransferFile(string Id, string Path, FileStamp Stamp);
public sealed record TransferPlan(string Address, int Port, string Alias, string Fingerprint, TransferFile[] Files);

public static class LocalSendTool
{
    public static async Task<WorkerEvent> RunAsync(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var address = request.Parameters.GetValueOrDefault("address", "");
        if (!IPAddress.TryParse(address, out var parsed)) throw new InvalidDataException("请输入接收端 IP 地址（不是网址）。");
        var port = int.Parse(request.Parameters.GetValueOrDefault("port", "53317"), CultureInfo.InvariantCulture);
        if (port is < 1 or > 65535) throw new InvalidDataException("端口超出范围。");
        var uri = new UriBuilder("https", parsed.ToString(), port).Uri;
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=RightToolbox", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        using var senderCertificate = TlsCertificates.Create(certificateRequest);
        var sender = new { alias = "RightToolbox", version = "2.0", deviceModel = "Windows", deviceType = "headless", fingerprint = Convert.ToHexString(SHA256.HashData(senderCertificate.RawData)), port = 53317, protocol = "https", download = false };
        if (request.Phase == "preview")
        {
            string? peerFingerprint = null;
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            handler.ClientCertificates.Add(senderCertificate);
            // Trust-on-first-use is limited to a metadata-only preview. No file data is sent here.
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate == null) return false;
                var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
                if (peerFingerprint != null && peerFingerprint != fingerprint) return false;
                peerFingerprint = fingerprint;
                return true;
            };
            using var client = new HttpClient(handler) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(10) };
            using var response = await client.PostAsJsonAsync("api/localsend/v2/register", sender, cancellation);
            EnsureSuccess(response);
            using var metadata = await ReadJsonAsync(response, cancellation);
            var alias = metadata.RootElement.GetProperty("alias").GetString() ?? "未命名设备";
            if (!(metadata.RootElement.GetProperty("version").GetString() ?? "").StartsWith("2.", StringComparison.Ordinal)) throw new InvalidDataException("接收端协议不是 LocalSend v2。");
            var files = request.Paths.Select(path => new TransferFile(Guid.NewGuid().ToString("N"), path, FileStamp.Read(path))).ToArray();
            var plan = new TransferPlan(address, port, alias, peerFingerprint ?? throw new IOException("没有收到设备证书。"), files);
            return new WorkerEvent { Type = "preview", Message = "请在接收端核对设备名与证书指纹，再确认发送。此步骤只交换设备元数据。", Plan = JsonSerializer.SerializeToElement(plan, Wire.Json),
                Rows = [new("接收设备", alias, "待核对", $"{address}:{port}"), new("证书 SHA-256", plan.Fingerprint, "待核对", "执行时将固定此证书，证书变化即停止。"),
                    .. files.Select(f => new ResultRow(Path.GetFileName(f.Path), alias, "待发送", $"{f.Stamp.Size:N0} bytes"))] };
        }
        var confirmed = request.Plan?.Deserialize<TransferPlan>(Wire.Json) ?? throw new InvalidDataException("请先连接预览并核对接收端。");
        if (confirmed.Address != address || confirmed.Port != port || !confirmed.Files.Select(f => f.Path).SequenceEqual(request.Paths, PathRules.Comparer))
            throw new InvalidDataException("接收端或选区与预览不一致。");
        return await SendAsync(uri, confirmed, senderCertificate, sender, request.Parameters.GetValueOrDefault("pin", ""), progress, cancellation);
    }

    private static async Task<WorkerEvent> SendAsync(Uri uri, TransferPlan plan, X509Certificate2 senderCertificate, object sender,
        string pin, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        handler.ClientCertificates.Add(senderCertificate);
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate != null &&
            StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(certificate.RawData)), plan.Fingerprint);
        using var client = new HttpClient(handler) { BaseAddress = uri, Timeout = Timeout.InfiniteTimeSpan };
        var streams = new Dictionary<string, FileStream>();
        string? session = null;
        var finished = false;
        try
        {
            var files = new Dictionary<string, object>();
            foreach (var file in plan.Files)
            {
                if (FileStamp.Read(file.Path) != file.Stamp) throw new IOException("文件在预览后有变化，请重新连接预览。");
                var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                streams.Add(file.Id, stream);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)).ToLowerInvariant(); stream.Position = 0;
                files.Add(file.Id, new { id = file.Id, fileName = Path.GetFileName(file.Path), size = stream.Length, fileType = Mime(file.Path), sha256 = hash });
            }
            progress(new WorkerEvent { Message = "等待接收端确认…", Total = files.Count });
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            preparation.CancelAfter(TimeSpan.FromMinutes(2));
            using var response = await client.PostAsJsonAsync("api/localsend/v2/prepare-upload" + (pin.Length == 0 ? "" : "?pin=" + Uri.EscapeDataString(pin)), new { info = sender, files }, preparation.Token);
            if (response.StatusCode == HttpStatusCode.NoContent) { finished = true; return new WorkerEvent { Type = "result", Message = "接收端确认无需传输文件。" }; }
            EnsureSuccess(response);
            using var metadata = await ReadJsonAsync(response, cancellation);
            session = metadata.RootElement.GetProperty("sessionId").GetString();
            if (string.IsNullOrEmpty(session) || session.Length > 1024) throw new InvalidDataException("接收端会话无效。");
            var accepted = metadata.RootElement.GetProperty("files").EnumerateObject().ToArray();
            var rows = new List<ResultRow>();
            for (var index = 0; index < accepted.Length; index++)
            {
                var entry = accepted[index]; var token = entry.Value.GetString();
                if (!streams.TryGetValue(entry.Name, out var stream) || string.IsNullOrEmpty(token) || token.Length > 4096) throw new InvalidDataException("接收端返回未知文件或令牌。");
                using var body = new StreamContent(stream, 128 * 1024);
                body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream"); body.Headers.ContentLength = stream.Length;
                using var upload = new HttpRequestMessage(HttpMethod.Post, "api/localsend/v2/upload?sessionId=" + Uri.EscapeDataString(session) + "&fileId=" + Uri.EscapeDataString(entry.Name) + "&token=" + Uri.EscapeDataString(token)) { Content = body };
                using var uploaded = await client.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, cancellation);
                EnsureSuccess(uploaded);
                var file = plan.Files.Single(f => f.Id == entry.Name);
                rows.Add(new(Path.GetFileName(file.Path), plan.Alias, "已发送"));
                progress(new WorkerEvent { Message = Path.GetFileName(file.Path), Current = index + 1, Total = accepted.Length });
            }
            foreach (var file in plan.Files.Where(f => !accepted.Any(a => a.Name == f.Id))) rows.Add(new(Path.GetFileName(file.Path), plan.Alias, "接收端未选择"));
            finished = true;
            return new WorkerEvent { Type = "result", Message = $"已发送 {accepted.Length}/{plan.Files.Length} 个文件。", Rows = rows.ToArray() };
        }
        finally
        {
            if (session != null && !finished)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { using var ignored = await client.PostAsync("api/localsend/v2/cancel?sessionId=" + Uri.EscapeDataString(session), null, deadline.Token); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            }
            foreach (var stream in streams.Values) await stream.DisposeAsync();
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        await response.Content.LoadIntoBufferAsync(128 * 1024, cancellation);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new IOException((int)response.StatusCode switch
        {
            401 => "接收端要求 PIN 或 PIN 不正确。", 403 => "接收端未同意或令牌失效。", 409 => "接收端正在处理另一会话。",
            422 => "接收端校验失败。", 429 => "请求过于频繁，请稍后再试。", _ => $"LocalSend 返回 HTTP {(int)response.StatusCode}。"
        });
    }

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    { ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".mp4" => "video/mp4", ".pdf" => "application/pdf", ".txt" => "text/plain", _ => "application/octet-stream" };
}
