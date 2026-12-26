using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace EndoraReplay.Tester.Video;

/// <summary>
/// Finds and (on Windows) downloads the two free tools the video links need: FFmpeg, which decodes any video file or
/// stream, and yt-dlp, which turns a YouTube (or similar) page link into a playable stream address. They are fetched
/// from their official GitHub releases into the tester's own folder, never installed system-wide.
/// </summary>
public sealed class VideoTools(string toolsFolder)
{
    public const string YtDlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    public const string FfmpegZipUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    public string Folder { get; } = toolsFolder;

    private static string Exe(string name) => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? name + ".exe" : name;

    /// <summary>Full path of the tool in the tester's folder or on PATH, or null.</summary>
    public string? Find(string name)
    {
        var local = Path.Combine(Folder, Exe(name));
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), Exe(name));
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public bool HasFfmpeg => Find("ffmpeg") is not null;
    public bool HasYtDlp => Find("yt-dlp") is not null;

    /// <summary>Downloads whatever is missing (Windows). Reports progress as text.</summary>
    public async Task DownloadAsync(HttpClient http, Action<string> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        if (!HasYtDlp)
        {
            progress("Downloading yt-dlp…");
            var bytes = await http.GetByteArrayAsync(YtDlpUrl, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(Folder, Exe("yt-dlp")), bytes, ct).ConfigureAwait(false);
        }
        if (!HasFfmpeg)
        {
            progress("Downloading FFmpeg (about 140 MB)…");
            var zipPath = Path.Combine(Folder, "ffmpeg.zip");
            await using (var src = await http.GetStreamAsync(FfmpegZipUrl, ct).ConfigureAwait(false))
            await using (var dst = File.Create(zipPath))
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            progress("Unpacking FFmpeg…");
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("ffmpeg.exe not found in the download.");
                entry.ExtractToFile(Path.Combine(Folder, "ffmpeg.exe"), overwrite: true);
            }
            File.Delete(zipPath);
        }
        progress("Video tools ready.");
    }
}

/// <summary>
/// Plays a video link as a camera: a video file on this PC, a direct stream (http/https, HLS .m3u8, rtmp, rtsp, srt,
/// udp) or a YouTube link of a cricket match. FFmpeg decodes it to the tester's picture size in real time; files loop
/// and streams reconnect by themselves.
/// </summary>
public sealed class VideoLinkPlayer : IDisposable
{
    private const int W = Frame.DefaultWidth, H = Frame.DefaultHeight;
    private readonly VideoTools _tools;
    private readonly object _gate = new();
    private readonly uint[] _latest = new uint[W * H];
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private Process? _process;
    private long _frames;

    public VideoLinkPlayer(string link, VideoTools tools)
    {
        Link = link.Trim().Trim('"');
        _tools = tools;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public string Link { get; }
    public string Status { get; private set; } = "Starting…";
    public bool HasPicture { get; private set; }
    public long FramesReceived => Interlocked.Read(ref _frames);
    public event Action<string>? Log;

    /// <summary>True for links that need yt-dlp to find the stream (YouTube, Facebook and other web pages).</summary>
    public static bool IsPageLink(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return false;
        var path = u.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".m3u8") || path.EndsWith(".mp4") || path.EndsWith(".mov") || path.EndsWith(".mkv") || path.EndsWith(".ts")
            || path.EndsWith(".webm") || path.EndsWith(".flv") || path.EndsWith(".mpd")) return false;
        return true;
    }

    /// <summary>Copies the latest picture. False until the first frame arrives.</summary>
    public bool CopyLatest(Frame target)
    {
        lock (_gate)
        {
            if (!HasPicture) return false;
            _latest.CopyTo(target.Pixels, 0);
            return true;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        KillProcess();
        try { _loop.Wait(2000); } catch (AggregateException) { }
        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PlayOnceAsync(ct).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                failures++;
                Status = e.Message;
                Log?.Invoke($"Video link {Link}: {e.Message}");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * Math.Max(1, failures))), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PlayOnceAsync(CancellationToken ct)
    {
        var ffmpeg = _tools.Find("ffmpeg") ?? throw new InvalidOperationException("FFmpeg is missing: press \"Get video tools\".");
        var input = Link;
        var isFile = File.Exists(Link);
        if (!isFile && IsPageLink(Link))
        {
            Status = "Finding the video stream…";
            input = await ResolveAsync(ct).ConfigureAwait(false);
        }
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        if (isFile) args.AddRange(["-stream_loop", "-1"]);
        else args.AddRange(["-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5"]);
        if (!input.StartsWith("http", StringComparison.OrdinalIgnoreCase)) args.RemoveAll(a => a.StartsWith("-reconnect", StringComparison.Ordinal) || a is "1" or "5");
        args.AddRange(["-re", "-i", input, "-an", "-sn",
            "-vf", $"fps=25,scale={W}:{H}:force_original_aspect_ratio=decrease,pad={W}:{H}:(ow-iw)/2:(oh-ih)/2",
            "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"]);
        var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg did not start.");
        lock (_gate) _process = p;
        var stderr = p.StandardError.ReadToEndAsync(ct);
        Status = "Connecting…";
        var buffer = new byte[W * H * 4];
        var stream = p.StandardOutput.BaseStream;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = 0;
                while (read < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                }
                if (read < buffer.Length) break;
                lock (_gate)
                {
                    Buffer.BlockCopy(buffer, 0, _latest, 0, buffer.Length);
                    for (var i = 0; i < _latest.Length; i++) _latest[i] |= 0xFF000000;
                    HasPicture = true;
                }
                Interlocked.Increment(ref _frames);
                Status = "Playing";
            }
        }
        finally
        {
            KillProcess();
        }
        var err = (await stderr.ConfigureAwait(false)).Trim();
        if (!ct.IsCancellationRequested) throw new IOException(err.Length > 0 ? "FFmpeg: " + err.Split('\n')[^1].Trim() : "The video ended or the stream stopped; restarting.");
    }

    private async Task<string> ResolveAsync(CancellationToken ct)
    {
        var ytdlp = _tools.Find("yt-dlp") ?? throw new InvalidOperationException("yt-dlp is missing: press \"Get video tools\" (needed for YouTube links).");
        var psi = new ProcessStartInfo(ytdlp) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-g", "--no-playlist", "-f", "best[height<=720][vcodec!=none]/best[vcodec!=none]/best", Link }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("yt-dlp did not start.");
        var output = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var error = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        var url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (p.ExitCode != 0 || string.IsNullOrEmpty(url))
            throw new InvalidOperationException("yt-dlp could not open the link: " + (error.Trim().Split('\n').LastOrDefault() ?? "no stream found"));
        return url;
    }

    private void KillProcess()
    {
        Process? p;
        lock (_gate)
        {
            p = _process;
            _process = null;
        }
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception) { }
        p.Dispose();
    }
}
