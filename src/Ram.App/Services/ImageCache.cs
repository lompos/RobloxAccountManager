using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ram.Core;

namespace Ram.App.Services;

/// <summary>Loads avatars and game icons in the background and keeps them on disk. A missing picture is never an error.</summary>
public sealed class ImageCache(RobloxConfig config) : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _parallel = new(6);
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> _images = new();

    public Task<ImageSource?> GetAsync(string? url) =>
        string.IsNullOrEmpty(url) ? Task.FromResult<ImageSource?>(null) : _images.GetOrAdd(url, u => Task.Run(() => LoadAsync(u)));

    private async Task<ImageSource?> LoadAsync(string url)
    {
        await _parallel.WaitAsync().ConfigureAwait(false);
        try
        {
            var file = Path.Combine(AppPaths.ImageCache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..32] + ".img");
            byte[] bytes;
            if (File.Exists(file)) bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            else
            {
                if (!IsAllowed(url)) return null;
                bytes = await _http.GetByteArrayAsync(url).ConfigureAwait(false);
                Directory.CreateDirectory(AppPaths.ImageCache);
                await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false);
            }
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 96;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException)
        {
            _images.TryRemove(url, out _);
            return null;
        }
        finally { _parallel.Release(); }
    }

    private bool IsAllowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        config.AllowedHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _http.Dispose();
}
