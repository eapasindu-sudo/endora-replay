using System.Net.Http;

namespace EndoraReplay.Core.Config;

/// <summary>
/// Tells the score website that a replay is on air, through the same endpoint its vMix script uses:
/// <c>GET {site}/api/replay/{username}?key={key}&amp;on=1|0</c>. The site's overlay then fades its graphics out and
/// shows its own REPLAY roundel, and brings them back on <c>on=0</c> or when calls stop for about 20 s. So while a
/// replay is on air this sends <c>on=1</c> again every few seconds.
/// Built from the site's documented behaviour (not yet run against the live site from this app).
/// </summary>
public sealed class ScoreSiteReplayClient(HttpClient http)
{
    /// <summary>Repeat interval while on air; well inside the site's 20 s timeout.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(5);

    // Starts as "off": nothing is sent until a replay goes on air, so the app never overrides the vMix script at start-up.
    private bool? _lastSent = false;
    private DateTime _lastSentUtc;

    public string Status { get; private set; } = "Idle";
    public bool LastCallOk { get; private set; } = true;

    /// <summary>
    /// The replay endpoint for an overlay link such as https://score.example.com/overlay/endora_admin, or null with the
    /// reason when the link is not an overlay link of the score site or the key is missing.
    /// </summary>
    public static (Uri? Url, string? Problem) BuildUrl(string? overlayLink, string? key, bool on)
    {
        if (!Uri.TryCreate(overlayLink?.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
            return (null, "The score link is not a web link.");
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(parts, p => p.Equals("overlay", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= parts.Length)
            return (null, "The score link is not a score-site overlay link (…/overlay/<username>).");
        if (string.IsNullOrWhiteSpace(key))
            return (null, "Enter the replay key from the scorer panel (Web version: vMix script).");
        var user = Uri.EscapeDataString(Uri.UnescapeDataString(parts[i + 1]));
        var url = new UriBuilder(u.Scheme, u.Host, u.Port, $"/api/replay/{user}")
        {
            Query = $"key={Uri.EscapeDataString(key.Trim())}&on={(on ? 1 : 0)}",
        }.Uri;
        return (url, null);
    }

    /// <summary>True when a call is due: the state changed, or it is on air and the heartbeat interval has passed.</summary>
    public bool Due(bool on, DateTime utcNow) =>
        _lastSent != on || !LastCallOk || (on && utcNow - _lastSentUtc >= Heartbeat);

    /// <summary>Sends the state if a call is due. Never throws; the outcome is in <see cref="Status"/>.</summary>
    public async Task SyncAsync(string? overlayLink, string? key, bool on, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!Due(on, now)) return;
        // After a failure, retry at the heartbeat pace instead of every tick.
        if (!LastCallOk && _lastSent == on && now - _lastSentUtc < Heartbeat) return;
        var (url, problem) = BuildUrl(overlayLink, key, on);
        _lastSent = on;
        _lastSentUtc = now;
        if (url is null)
        {
            LastCallOk = false;
            Status = problem!;
            return;
        }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var resp = await http.GetAsync(url, cts.Token).ConfigureAwait(false);
            LastCallOk = resp.IsSuccessStatusCode;
            Status = resp.IsSuccessStatusCode
                ? on ? "Score site told: replay on air." : "Score site told: replay over."
                : $"Score site answered {(int)resp.StatusCode} {resp.ReasonPhrase}" + ((int)resp.StatusCode is 401 or 403 ? " — check the replay key." : ".");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            LastCallOk = false;
            Status = "Could not reach the score site: " + (e is TaskCanceledException ? "timed out" : e.Message);
        }
    }
}
