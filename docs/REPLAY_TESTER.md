# Endora Replay Tester

A separate Windows app (`EndoraReplayTester.exe`, its own installer and its own updates) that stands in for the
hardware, so the whole Endora set-up can be checked on one PC before a match:

| Real thing | In the tester |
|---|---|
| ATEM Mini Extreme | **Mock ATEM** on UDP 9910: Program/Preview, CUT, AUTO (mix, dip, wipe, push), T-bar, 4 upstream keys, 2 DSKs, fade to black, input names, tally, multiview |
| Replay PC: vMix | **Mock vMix** on TCP 8099: black Colour input, Replay input (play, pause, events, cameras 1-8, speed), Camera 1-4 inputs, Camera 5 (Drone), Stinger 1-4 with a length and transition point |
| Replay PC: display 1 → ATEM 6 | The mock vMix output (black, replay, cameras, stinger) |
| Replay PC: display 2 → ATEM 7 | Mock scoreboard: a score bar on black, ticking by itself or from buttons |
| Playout PC → ATEM 5 | Mock playout picture, or the **real playout PC over NDI** (set the input to NDI and pick its NDI source) |
| Cameras → ATEM 1-4 | Four cameras, each playing a **cricket match video link** (YouTube, a file or a stream), or a drawn mock camera. The same four cameras are the mock vMix's Camera 1-4 inputs |
| Drone → ATEM 8 | Camera 5, a drone: its own video link, or a drawn top-down orbit of the ground. Also the mock vMix's Camera 5 input |
| This PC's own outputs | Any ATEM input can show **a display or a window of this PC**, e.g. Endora's real replay output or scoreboard window |

![Multiview](images/tester-multiview.png)

## Connecting Endora

Endora Replay and Endora Score connect to the tester exactly as to the real equipment (the *Connect Endora* tab lists
this PC's addresses):

- Endora Replay → ATEM address = the tester PC (127.0.0.1 on the same PC), backend *Network protocol (LibAtem)*;
  vMix address = the tester PC, port 8099 (close the real vMix on that PC, both use 8099); *ATEM input from vMix* = 6;
  *ATEM cut after* / *Stinger length* = the tester's stinger transition point / length (500 / 1000 ms by default);
  scoreboard on ATEM input 7, DSK 2, *Hide during replay* on.
- Endora Score → ATEM IP = the tester PC, replay input 6.

## Full system check

*Run full system check* plays a replay in the mock vMix the way the vMix operator would and checks, with timings:

1. Endora connected to the ATEM and to vMix.
2. Ready state: camera on Program, vMix on black, scoreboard on air.
3. Endora cuts the ATEM to the replay input; the stinger goes into the replay and the ATEM cut lands on the stinger's
   transition point (within 150 ms); the keyed stinger on DSK 1 is on before the stinger and off after the cut, with
   vMix on black when it comes on; the scoreboard is hidden; no black frames on Program.
4. The replay stays on air while it plays; when it stops, Endora runs the stinger back, cuts to the camera that was on
   before, restores the scoreboard, and leaves vMix on black; no black frames.
5. Optional: REPLAY and LIVE through Endora's phone-remote / Companion URL (enter the access code).
6. Optional: the ATEM and vMix drop every connection; Endora must reconnect.

Each failed step says what to change. *Copy report* gives the steps and a millisecond timeline.

## Outputs

Program, Preview, the multiview, or any input (for example the replay feed and the scoreboard feed) can be opened in
a window or full screen on any display.

## Match videos

Cameras 1-5 (5 is the drone) play the links in the *Cameras* tab. Playing needs FFmpeg and, for YouTube links, yt-dlp; the tester
downloads both from their official GitHub releases into `%LocalAppData%\EndoraReplayTester\tools` the first time
(or press *Get video tools*). Files loop; streams reconnect. The vMix replay picture shows the live camera with a
REPLAY label (the mock does not record).

## Playout PC over NDI

In *ATEM inputs*, set input 5 (or any input) to *NDI*, open its list to see the NDI sources on the network, pick the
playout PC's output and press *Apply*. The picture is scaled to fit with black bars and shows NO NDI SIGNAL while
nothing arrives; it reconnects by itself. NDI needs the free NDI Runtime: *Score & playout → Install NDI Runtime*
downloads NDI's own installer, the same way Endora does.

## Updates

The tester updates from the same GitHub releases as Endora Replay, on its own Velopack channel `tester`
(`EndoraReplayTester-tester-Setup.exe`), so neither app ever installs the other's package.

## What is tested

The mock ATEM and mock vMix are tested against Endora's own LibAtem backend, vMix client and vMix automation over real
sockets: Keyed, Cover-cut and ATEM-only modes pass the full check, including the pictures and the reconnects, and
wrong settings (wrong ATEM input, cut point not matching the stinger, scoreboard not hidden) are reported. The WPF
screen, the display/window capture and YouTube playback are built but not yet run on Windows. The official Blackmagic
SDK backend and ATEM Software Control are not supported by the mock (it speaks the protocol LibAtem uses).
