using System.Runtime.InteropServices;
using EndoraReplay.Hardware.Ndi;
using EndoraReplay.Tester.Video;

namespace EndoraReplay.App.Services
{
    /// <summary>Lets Endora's shared NDI Runtime installer name the tester in its download request.</summary>
    internal static class UpdateService
    {
        public static string CurrentVersionText => "Tester-" + EndoraReplay.Tester.App.TesterUpdateService.CurrentVersion;
    }
}

namespace EndoraReplay.Tester.App
{
    /// <summary>
    /// Feeds an ATEM input of the mock from an NDI source on the network, for example the real playout PC's NDI output.
    /// Receives BGRA on its own thread and scales the picture to the tester's size (whole picture, black bars).
    /// Needs the NDI Runtime (the tester offers NDI's own installer). Reconnects by itself.
    /// </summary>
    public sealed class NdiFrameSource : IFrameSource, IDisposable
    {
        private readonly string _sourceName;
        private readonly object _gate = new();
        private readonly Frame _latest = new();
        private readonly Thread _thread;
        private volatile bool _stop;
        private string _status = "connecting";
        private bool _ok;
        private long _lastFrame;

        public NdiFrameSource(string sourceName)
        {
            _sourceName = sourceName;
            _thread = new Thread(Run) { IsBackground = true, Name = "Tester NDI" };
            _thread.Start();
        }

        public string Description => $"NDI: {_sourceName} ({_status})";

        /// <summary>NDI sources seen on the network (waits up to <paramref name="waitMs"/>).</summary>
        public static IReadOnlyList<string> FindSources(int waitMs = 1500) =>
            NdiInterop.UnavailableReason is null ? NdiInterop.FindSources(waitMs) : [];

        public static string? UnavailableReason => NdiInterop.UnavailableReason;

        public static void Retry() => NdiInterop.Retry();

        public void Render(Frame target, long ms)
        {
            lock (_gate)
            {
                if (_ok && Environment.TickCount64 - _lastFrame < 2000)
                {
                    _latest.CopyTo(target);
                    return;
                }
            }
            Painter.Fill(target, Frame.Rgb(20, 0, 30));
            Painter.Text(target, "NO NDI SIGNAL", target.Width / 2, target.Height / 2 - 50, 40, Frame.Rgb(255, 210, 255), TextAlign.Center);
            Painter.Text(target, _sourceName, target.Width / 2, target.Height / 2 + 5, 26, Frame.Rgb(230, 230, 230), TextAlign.Center);
            Painter.Text(target, _status, target.Width / 2, target.Height / 2 + 45, 22, Frame.Rgb(200, 200, 200), TextAlign.Center);
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(1500);
        }

        private void Run()
        {
            while (!_stop)
            {
                if (NdiInterop.UnavailableReason is { } why)
                {
                    _status = why;
                    Sleep(3000);
                    NdiInterop.Retry();
                    continue;
                }
                IntPtr recv = IntPtr.Zero, name = IntPtr.Zero, recvName = IntPtr.Zero;
                try
                {
                    name = Marshal.StringToCoTaskMemUTF8(_sourceName);
                    recvName = Marshal.StringToCoTaskMemUTF8("Endora Replay Tester");
                    var settings = new NdiInterop.RecvCreateV3
                    {
                        source_to_connect_to = new NdiInterop.Source { p_ndi_name = name },
                        color_format = NdiInterop.RecvColorFormat.BGRX_BGRA,
                        bandwidth = NdiInterop.RecvBandwidth.Highest,
                        allow_video_fields = false,
                        p_ndi_recv_name = recvName,
                    };
                    recv = NdiInterop.NDIlib_recv_create_v3(ref settings);
                    if (recv == IntPtr.Zero)
                    {
                        _status = "could not create an NDI receiver";
                        Sleep(3000);
                        continue;
                    }
                    _status = "waiting for video";
                    Frame? staging = null;
                    while (!_stop)
                    {
                        var v = new NdiInterop.VideoFrameV2();
                        if (NdiInterop.NDIlib_recv_capture_v2(recv, ref v, IntPtr.Zero, IntPtr.Zero, 1000) != NdiInterop.FrameType.Video)
                        {
                            if (Environment.TickCount64 - _lastFrame > 2000) _status = "no video from the source";
                            continue;
                        }
                        try
                        {
                            if (staging is null || staging.Width != v.xres || staging.Height != v.yres) staging = new Frame(v.xres, v.yres);
                            var stride = v.line_stride_in_bytes > 0 ? v.line_stride_in_bytes : v.xres * 4;
                            var row = new int[v.xres];
                            for (var y = 0; y < v.yres; y++)
                            {
                                Marshal.Copy(v.p_data + y * stride, row, 0, v.xres);
                                Buffer.BlockCopy(row, 0, staging.Pixels, y * v.xres * 4, v.xres * 4);
                            }
                        }
                        finally { NdiInterop.NDIlib_recv_free_video_v2(recv, ref v); }
                        lock (_gate)
                        {
                            Fit(staging, _latest);
                            _ok = true;
                            _lastFrame = Environment.TickCount64;
                        }
                        _status = $"{staging.Width}×{staging.Height}";
                    }
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException)
                {
                    _status = e.Message;
                    Sleep(3000);
                }
                finally
                {
                    if (recv != IntPtr.Zero) NdiInterop.NDIlib_recv_destroy(recv);
                    if (name != IntPtr.Zero) Marshal.FreeCoTaskMem(name);
                    if (recvName != IntPtr.Zero) Marshal.FreeCoTaskMem(recvName);
                }
            }
        }

        /// <summary>Scales the whole picture into the target with black bars, keeping its shape.</summary>
        private static void Fit(Frame src, Frame dst)
        {
            var scale = Math.Min((double)dst.Width / src.Width, (double)dst.Height / src.Height);
            var w = (int)Math.Round(src.Width * scale);
            var h = (int)Math.Round(src.Height * scale);
            if (w != dst.Width || h != dst.Height) Painter.Fill(dst, 0xFF000000);
            Scale.Into(src, dst, (dst.Width - w) / 2, (dst.Height - h) / 2, w, h);
            var p = dst.Pixels;
            for (var i = 0; i < p.Length; i++) p[i] |= 0xFF000000;
        }

        private void Sleep(int ms)
        {
            var until = Environment.TickCount64 + ms;
            while (!_stop && Environment.TickCount64 < until) Thread.Sleep(50);
        }
    }
}
