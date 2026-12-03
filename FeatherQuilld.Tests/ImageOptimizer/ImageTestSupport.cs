using System.Net;
using System.Text;
using System.Net.Sockets;
using FeatherQuilld.Utils.Config.System;
using FeatherQuilld.Utils.Proxy.ImageOptimizer;
using FeatherQuilld.Utils.WebSpaces;
using NetVips;
using AppConfig = FeatherQuilld.Utils.Config.Config;

namespace FeatherQuilld.Tests.ImageOptimizer;

internal static class ImageTestSupport
{
    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>A photo-like gradient (noise keeps encoders honest about size).</summary>
    public static byte[] Jpeg(int width, int height, int quality = 92)
    {
        using var x = Image.Xyz(width, height);
        using var bands = x.ExtractBand(0) * (255.0 / width);
        using var noise = Image.Gaussnoise(width, height, sigma: 20);
        using var r = (bands + noise).Cast(Enums.BandFormat.Uchar);
        using var rgb = r.Bandjoin(r.Flip(Enums.Direction.Horizontal), r.Flip(Enums.Direction.Vertical));
        return rgb.JpegsaveBuffer(q: quality);
    }

    public static byte[] Png(int width, int height)
    {
        using var x = Image.Xyz(width, height);
        using var a = (x.ExtractBand(0) * (255.0 / width)).Cast(Enums.BandFormat.Uchar);
        using var noise = Image.Gaussnoise(width, height, sigma: 30).Cast(Enums.BandFormat.Uchar);
        using var rgb = a.Bandjoin(noise, a);
        return rgb.PngsaveBuffer(compression: 1);
    }

    /// <summary>Valid PNG signature + IHDR claiming a huge canvas, almost no data: a decompression bomb shape.</summary>
    public static byte[] HugePngHeader(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, width);
        WriteBe(ihdr, 4, height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR"u8.ToArray(), ihdr);
        WriteChunk(ms, "IDAT"u8.ToArray(), [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        WriteChunk(ms, "IEND"u8.ToArray(), []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, byte[] type, byte[] data)
    {
        var len = new byte[4];
        WriteBe(len, 0, data.Length);
        s.Write(len);
        s.Write(type);
        s.Write(data);
        var crcInput = type.Concat(data).ToArray();
        var crc = new byte[4];
        WriteBe(crc, 0, unchecked((int)Crc32(crcInput)));
        s.Write(crc);
    }

    private static void WriteBe(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }

    /// <summary>Tiny HTTP/1.1 backend on loopback (unlike HttpListener it does not care about the Host header).</summary>
    public sealed class FakeBackend : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }
        public int Hits;

        public FakeBackend(Func<string, string?, (int Status, string ContentType, Dictionary<string, string> Headers, byte[] Body)> handler)
            : this((path, inm, _) => handler(path, inm))
        {
        }

        /// <summary>Handler receives the request path, the If-None-Match value and the Accept value.</summary>
        public FakeBackend(Func<string, string?, string?, (int Status, string ContentType, Dictionary<string, string> Headers, byte[] Body)> handler)
        {
            _listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    System.Net.Sockets.TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var buf = new byte[65536];
                            var sb = new StringBuilder();
                            while (!sb.ToString().Contains("\r\n\r\n"))
                            {
                                var n = await stream.ReadAsync(buf);
                                if (n == 0) return;
                                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                            }

                            var lines = sb.ToString().Split("\r\n");
                            var parts = lines[0].Split(' ');
                            string? inm = null;
                            string? accept = null;
                            foreach (var l in lines.Skip(1))
                            {
                                if (l.StartsWith("If-None-Match:", StringComparison.OrdinalIgnoreCase))
                                    inm = l[14..].Trim();
                                if (l.StartsWith("Accept:", StringComparison.OrdinalIgnoreCase))
                                    accept = l[7..].Trim();
                            }
                            Interlocked.Increment(ref Hits);
                            var (status, ct, headers, body) = handler(parts[1], inm, accept);
                            var head = $"HTTP/1.1 {status} X\r\n" + (ct.Length > 0 ? $"Content-Type: {ct}\r\n" : "")
                                       + (status == 304 ? "" : $"Content-Length: {body.Length}\r\n")
                                       + "Connection: close\r\n";
                            foreach (var (k, v) in headers)
                                head += $"{k}: {v}\r\n";
                            head += "\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                            if (status != 304 && parts[0] != "HEAD")
                                await stream.WriteAsync(body);
                        }
                    });
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }

    public static AppConfig Config(string root, int optimizerPort, string provider = "caddy") => new()
    {
        System = new SystemConfig
        {
            RootDirectory = root,
            Data = Path.Combine(root, "data"),
            DiskLimiterMode = "none",
            Proxy = new ProxyConfig
            {
                Enabled = true,
                Provider = provider,
                ConfigPath = Path.Combine(root, "proxy", "generated.conf"),
                ImageOptimizer = new ImageOptimizerConfig
                {
                    Port = optimizerPort,
                    MinFreeDiskMb = 0,
                },
            },
        },
    };

    public static WebSpace Space(Guid uuid, string domain, int backendPort = 0, Action<ImageOptimizationSettings>? images = null,
        bool staticCache = false) => new()
        {
            Uuid = uuid,
            Domains = [domain],
            Ssl = false,
            BackendPort = backendPort,
            DocumentRoot = "public",
            Runtime = backendPort > 0 ? "php" : "static",
            CreatedAt = DateTimeOffset.UtcNow,
            Performance = PerformanceSettingsSanitizer.Sanitize(new PerformanceSettings
            {
                Images = Configure(images),
                StaticCache = new StaticCacheSettings { Enabled = staticCache },
            }),
        };

    private static ImageOptimizationSettings Configure(Action<ImageOptimizationSettings>? images)
    {
        var s = new ImageOptimizationSettings { Enabled = true, Webp = true, Avif = true };
        images?.Invoke(s);
        return s;
    }

    public static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "fq-img-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    public static HttpRequestMessage Get(int port, string path, Guid space, string token, string host,
        string accept = "image/avif,image/webp,image/apng,image/*,*/*;q=0.8")
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
        msg.Headers.Host = host;
        msg.Headers.TryAddWithoutValidation("Accept", accept);
        msg.Headers.TryAddWithoutValidation(ImageOptimizerHeaders.Space, space.ToString("D"));
        msg.Headers.TryAddWithoutValidation(ImageOptimizerHeaders.Token, token);
        return msg;
    }
}
