using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace BossRule;

internal sealed record HotfixPreview(HotfixAsset Asset, LiveArenaPolicy.Module Module);

internal static class GitHubHotfix {
    private const string Repo = "Jacobious52/silkbound";
    private static readonly HttpClient Http = new();
    public static async Task<HotfixPreview?> Fetch(string? requested, CancellationToken token) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var json = await Read($"https://api.github.com/repos/{Repo}/releases/tags/{HotfixCatalog.Tag}", 1024 * 1024, timeout.Token).ConfigureAwait(false);
        var asset = HotfixCatalog.Select(JObject.Parse(Encoding.UTF8.GetString(json)), requested);
        if (asset == null) return null;
        var bytes = await Read($"https://github.com/{Repo}/releases/download/{HotfixCatalog.Tag}/{asset.Name}", asset.Size, timeout.Token).ConfigureAwait(false);
        using var sha = SHA256.Create();
        var hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        if (bytes.Length != asset.Size || hash != asset.Hash) throw new InvalidDataException("Download digest mismatch");
        return new(asset, new LiveArenaPolicy.Module(hash, bytes));
    }

    private static async Task<byte[]> Read(string url, int limit, CancellationToken token) {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Silkbound-Debug/602");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0) {
            if (output.Length + n > limit) throw new InvalidDataException("Oversized download");
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }
}
