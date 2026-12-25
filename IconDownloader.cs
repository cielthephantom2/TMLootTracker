namespace TMLootTracker
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using SkiaSharp;

    // Fetches missing item art from the PoE2DB image CDN into the plugin's icons folder, as 64x64 PNG.
    // The key is the same "Art/2DItems/..." path that PoE2DB lists as the item's icon.
    internal sealed class IconDownloader : IDisposable
    {
        private const string Cdn = "https://cdn.poe2db.tw/image/";
        private const int Size = 64;

        private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
        private readonly CancellationTokenSource stop = new();
        private readonly string iconsDir;
        private readonly Dictionary<string, DateTime> notBefore = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<(string Key, string Path)> ready = new();

        internal IconDownloader(string iconsDir)
        {
            this.iconsDir = iconsDir;
            this.http.DefaultRequestHeaders.Add("User-Agent", "GameHelper-Plugin");
        }

        // Render thread. A path has to stay on screen for a moment before it is requested, so typing
        // one into the settings does not ask for every prefix.
        internal void Request(string key)
        {
            if (!IsArtPath(key)) return;
            var now = DateTime.UtcNow;
            if (!this.notBefore.TryGetValue(key, out var time))
            {
                this.notBefore[key] = now.AddSeconds(1.5);
                return;
            }

            if (now < time) return;
            this.notBefore[key] = now.AddMinutes(10); // also the retry delay after a failure
            _ = Task.Run(() => this.DownloadAsync(key, this.stop.Token));
        }

        internal bool TryTakeReady(out string key, out string path)
        {
            bool any = this.ready.TryDequeue(out var item);
            (key, path) = any ? item : (string.Empty, string.Empty);
            return any;
        }

        internal static bool IsArtPath(string key) =>
            key.StartsWith("Art/2DItems/", StringComparison.OrdinalIgnoreCase) && !key.EndsWith('/') &&
            key.Split('/').All(part => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));

        private async Task DownloadAsync(string key, CancellationToken token)
        {
            try
            {
                var data = await this.http.GetByteArrayAsync($"{Cdn}{key}.webp", token).ConfigureAwait(false);
                var path = Path.Join(this.iconsDir, key.Replace('/', Path.DirectorySeparatorChar) + ".png");
                SavePng(data, path);
                if (!token.IsCancellationRequested) this.ready.Enqueue((key, path));
            }
            catch (Exception)
            {
                // The placeholder circle stays; Request tries again later.
            }
        }

        internal static void SavePng(byte[] data, string path)
        {
            using var source = SKBitmap.Decode(data) ?? throw new InvalidDataException("not an image");
            using var target = new SKBitmap(Size, Size);
            using (var canvas = new SKCanvas(target))
            {
                canvas.Clear(SKColors.Transparent);
                float scale = Math.Min(Size / (float)source.Width, Size / (float)source.Height);
                float w = source.Width * scale, h = source.Height * scale;
                canvas.DrawBitmap(source, SKRect.Create((Size - w) / 2, (Size - h) / 2, w, h),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }

            using var image = SKImage.FromBitmap(target);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, png.ToArray());
                File.Move(temp, path, true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public void Dispose()
        {
            this.stop.Cancel();
            this.http.Dispose();
        }
    }
}
