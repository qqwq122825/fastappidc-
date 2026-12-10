using System.Net.Http;

namespace OfflineTaskUiHost;

// Never attach the local access token to a cross-origin or unexpected resource URL.
internal static class DesktopDownloadRequest
{
    internal static HttpRequestMessage Create(string baseUrl, string resource, string token)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var origin) ||
            origin.Scheme is not ("http" or "https") ||
            string.IsNullOrEmpty(resource) || !resource.StartsWith('/') || resource.StartsWith("//") ||
            !Uri.TryCreate(origin, resource, out var target) ||
            target.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority) ||
            !target.AbsolutePath.StartsWith("/file-exports/", StringComparison.Ordinal) ||
            !target.AbsolutePath.EndsWith("/download", StringComparison.Ordinal) ||
            target.Fragment.Length != 0 || target.UserInfo.Length != 0)
            throw new InvalidOperationException("下载地址无效。");
        var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Add("X-Node-Token", token);
        return request;
    }
}
