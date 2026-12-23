using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RServer.Wiki.Storage;

public sealed record DriveUploadResult(string FileId, string WebViewLink, string FolderId, string FolderPath);

public sealed class GoogleDriveUploadHelper
{
    private readonly HttpClient _http;

    public GoogleDriveUploadHelper(HttpClient http)
    {
        _http = http;
    }

    public async Task<string> EnsureFolderAsync(string accessToken, string folderName, CancellationToken ct = default)
    {
        var safeFolder = folderName.Replace("'", "\\'");
        var query = Uri.EscapeDataString(
            $"name = '{safeFolder}' and mimeType = 'application/vnd.google-apps.folder' and 'root' in parents and trashed = false");
        using var searchReq = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://www.googleapis.com/drive/v3/files?q={query}&fields=files(id,name)&pageSize=1");
        searchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var searchRes = await _http.SendAsync(searchReq, ct);
        if (searchRes.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(await searchRes.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("files", out var files) && files.GetArrayLength() > 0)
            {
                var id = files[0].GetProperty("id").GetString();
                if (!string.IsNullOrWhiteSpace(id)) return id;
            }
        }

        // Create folder in My Drive root if it does not exist yet
        var metaJson = JsonSerializer.Serialize(new
        {
            name = folderName,
            mimeType = "application/vnd.google-apps.folder",
            parents = new[] { "root" }
        });

        using var createReq = new HttpRequestMessage(
            HttpMethod.Post,
            "https://www.googleapis.com/drive/v3/files?fields=id,name");
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        createReq.Content = new StringContent(metaJson, Encoding.UTF8, "application/json");

        using var createRes = await _http.SendAsync(createReq, ct);
        createRes.EnsureSuccessStatusCode();
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync(ct));
        return createdDoc.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("Google Drive did not return a folder ID.");
    }

    public async Task<DriveUploadResult> UploadToFolderAsync(
        string accessToken,
        string folderName,
        string storedFileName,
        string contentType,
        byte[] fileBytes,
        CancellationToken ct = default)
    {
        var folderId = await EnsureFolderAsync(accessToken, folderName, ct);

        var boundary = "rserver_" + Guid.NewGuid().ToString("N");
        var metadataJson = JsonSerializer.Serialize(new
        {
            name = storedFileName,
            parents = new[] { folderId }
        });

        using var body = new MemoryStream();
        var headerPart =
            $"--{boundary}\r\n" +
            "Content-Type: application/json; charset=UTF-8\r\n\r\n" +
            metadataJson + "\r\n" +
            $"--{boundary}\r\n" +
            $"Content-Type: {contentType}\r\n\r\n";
        var headerBytes = Encoding.UTF8.GetBytes(headerPart);
        var footerBytes = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");

        body.Write(headerBytes, 0, headerBytes.Length);
        body.Write(fileBytes, 0, fileBytes.Length);
        body.Write(footerBytes, 0, footerBytes.Length);
        body.Position = 0;

        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id,webViewLink");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Content = new StreamContent(body);
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");

        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();

        using var resDoc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var fileId = resDoc.RootElement.GetProperty("id").GetString() ?? string.Empty;
        var webViewLink = resDoc.RootElement.TryGetProperty("webViewLink", out var linkProp)
            ? linkProp.GetString() ?? string.Empty
            : $"https://drive.google.com/file/d/{fileId}/view";

        return new DriveUploadResult(fileId, webViewLink, folderId, $"My Drive/{folderName}");
    }

    public async Task<byte[]?> DownloadAsync(string accessToken, string fileId, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?alt=media");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null;
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task DeleteAsync(string accessToken, string fileId, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Delete,
            $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var _ = await _http.SendAsync(req, ct);
    }
}
