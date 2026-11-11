using System.Net;

namespace XboxPrefill.Test;

/// <summary>
/// Stands in for the Xbox services a run reads before it downloads: the owned library (titlehub), the catalog
/// (one package per product) and the package service. Every package is at revision-1 and holds one file of the
/// given size.
/// </summary>
internal sealed class CatalogHandler : HttpMessageHandler
{
    private readonly IReadOnlyList<string> _library;
    private readonly long _fileSize;

    public CatalogHandler(IReadOnlyList<string> library, long fileSize)
    {
        _library = library;
        _fileSize = fileSize;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        string json;
        if (uri.AbsolutePath.Contains("titlehistory", StringComparison.OrdinalIgnoreCase))
        {
            json = "{\"titles\":[" + string.Join(",", _library.Select((id, index) =>
                $"{{\"titleId\":\"{index + 1}\",\"pfn\":\"{id}.Pfn\",\"name\":\"Game {id}\",\"type\":\"Game\",\"productId\":\"{id}\"}}")) + "]}";
        }
        else if (uri.Query.Contains("bigIds=", StringComparison.Ordinal))
        {
            const string key = "bigIds=";
            var begin = uri.Query.IndexOf(key, StringComparison.Ordinal) + key.Length;
            var end = uri.Query.IndexOf('&', begin);
            var productId = Uri.UnescapeDataString(end < 0 ? uri.Query[begin..] : uri.Query[begin..end]);
            json = $"{{\"Products\":[{{\"ProductId\":\"{productId}\",\"DisplaySkuAvailabilities\":[{{\"Sku\":{{\"Properties\":{{\"Packages\":[{{\"ContentId\":\"content-{productId}\",\"PackageFormat\":\"xvc\"}}]}}}}}}]}}]}}";
        }
        else
        {
            var contentId = uri.AbsolutePath.Split('/').Last();
            json = $"{{\"PackageFound\":true,\"ContentId\":\"{contentId}\",\"VersionId\":\"1\",\"Version\":\"revision-1\",\"PackageFiles\":[{{\"FileName\":\"file.bin\",\"FileSize\":{_fileSize},\"RelativeUrl\":\"/filestreamingservice/files/{contentId}\",\"CdnRootPaths\":[\"https://assets1.xboxlive.com\"]}}]}}";
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}
