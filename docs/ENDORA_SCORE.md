# Endora Score (laptop app)

Endora Score runs on a Windows laptop whose HDMI output is plugged into an ATEM input. It puts two things on that
HDMI output:

- the **score web link** from the scoring service (the overlay link you would open in a browser or OBS), and
- the **live NDI output of the playout PC** (Endora Replay, vMix, or any NDI sender on the same network).

Nothing is recorded. The NDI feed is shown live.

## Output modes

| Key | Mode | HDMI output shows | Use it for |
|---|---|---|---|
| F1 | **Score only** | Score page on black | Keying the score over Program with an ATEM luma key |
| F2 | **NDI + score** | Playout NDI picture with the score page on top | Taking the laptop input to Program with the score burnt in |
| F3 | **NDI only** | Playout NDI picture | Taking the playout picture to Program without the score |

Other keys: **F4** replay on/off by hand, **F5** reloads the score page, **F8** puts the ATEM score key on or off air.

**NDI picture size** (HDMI output section): *Fill the screen* (default) fills the whole output with no black bars,
cropping the edges if the NDI picture has another shape; *Fit* shows the whole picture with bars; *Stretch* stretches it.

## Replay: score hides, REPLAY badge at the bottom right

A replay counts as on air when the ATEM Program is the **ATEM replay input** (default 6, the vMix replay input; set 8 if Endora Replay feeds HDMI 8; needs ATEM control on), or
while **REPLAY (F4)** is pressed. Who draws the replay look is chosen under **Replay**:

- **Score site does it** (default). For the Endora score site overlay link (`…/overlay/<username>`). The app calls the
  site's replay endpoint, the same one the vMix script uses (`/api/replay/<username>?key=…&on=1|0`), and repeats it every
  5 s while the replay is on air. The site's overlay then fades its graphics out and shows its own REPLAY roundel, and
  brings them back on `on=0` (or by itself if calls stop for 20 s). Enter the **replay key** from the scorer panel
  ("Web version: vMix script"); it is stored only in the laptop's settings file. Nothing on the site is changed.
- **This app does it**. For any other score link: the app hides the score page and draws its own turning REPLAY badge
  (the same one as Endora Replay's output).

Only one of the two is ever used, so there is never a second badge. If the vMix script is also running, both send the
replay state to the site; use one trigger per show (the vMix script for vMix replays, this app for Endora Replay on the
ATEM).

The big screen on the left of the app is a live mirror of the HDMI output, score page included.

## Set-up

1. Install with `EndoraScore-score-Setup.exe` (from the GitHub release or the CI build artifact). It updates itself
   from the same GitHub releases as Endora Replay, on its own update channel.
2. Plug the laptop's HDMI into a free ATEM input. In Windows press **Win+P → Extend**, then in Display settings set the
   HDMI display to **1920×1080** and the same rate as the production (50 Hz for 1080p50).
3. Start Endora Score. With one external display it is chosen automatically; otherwise pick it under **HDMI output**.
4. **Score link**: paste the scoring service's overlay link and press **Load link** (or Enter). If the page is laid out
   for another size, use **Zoom**. The page is muted and cannot open pop-ups.
5. **Playout NDI**: press **Install NDI Runtime** if the app asks for it (NDI's own installer, accept its licence),
   then **Find**, choose the playout source and **Connect**. It reconnects by itself if the playout PC restarts.
6. **ATEM (optional)**: turn on "Control the ATEM score key", enter the ATEM IP address and the ATEM input number of the
   laptop, and choose DSK 2 or upstream key 1. The key is a hard luma key (clip 3 %, gain 100 %), so only the black
   background is keyed out.

## How the ATEM key is kept safe

A luma key of the laptop input keys everything bright on that input. That is only right while the laptop shows the
score on black. With the NDI picture underneath, the key would lay the bright parts of the playout picture over
Program. So:

- Changing to **NDI + score** or **NDI only** takes the key **off first**, then changes the picture. If the key cannot
  be taken off (ATEM not answering), the picture is not changed and the app says so.
- Changing back to **Score only** shows black first, then puts the key on again (with "Key on with SCORE ONLY" on).
- F8 refuses to put the key on air in the NDI modes.
- The app never changes Program, Preview or transitions.

Without ATEM control the app reminds the operator to check the key on the ATEM when choosing an NDI mode.

## Files

Settings: `%LocalAppData%\EndoraScore\settings.json`. Logs: `%LocalAppData%\EndoraScore\logs`.

## Status

| Item | Status |
|---|---|
| Settings, validation, key safety rules | **Tested** (unit tests) |
| Score page over the NDI picture (WebView2 composition control, transparent background) | **Built, untested on Windows** |
| NDI live receive (uncompressed BGRA, no JPEG step) | **Built, untested with a real NDI source** |
| HDMI output window and placement | **Built, untested on the target laptop** |
| ATEM key control (LibAtem network protocol) | **Built, untested on the real switcher from this app** |
| Replay look: score-site call, app badge, ATEM Program follow | **Tested** (unit tests for the rules and the call); **untested against the live site** |
| Audio from NDI | **Not included**: the HDMI output carries no NDI audio |

See the hardware checks at the end of [HARDWARE_VALIDATION.md](HARDWARE_VALIDATION.md#endora-score-laptop).
