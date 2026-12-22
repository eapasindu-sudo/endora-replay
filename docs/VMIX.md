# vMix replay mode

vMix makes the replays. Endora watches vMix over its TCP API and drives the ATEM and the scoreboard:

1. The vMix replay input starts playing.
2. Endora tells vMix to play the stinger on the replay output, keys that ATEM input over the live camera (DSK 1, luma key on black), and cuts the ATEM to the vMix input when the stinger covers the picture.
3. The scoreboard (DSK 2) goes off air.
4. The replay stops in vMix.
5. The vMix stinger plays again and the ATEM cuts back to the camera that was on air before.
6. The scoreboard comes back, if it was on air before.

Cut and Mix (ATEM AUTO) can be chosen instead of the stinger, separately for going in and coming out.

## Wiring (ATEM Mini Extreme)

| Signal | ATEM input | Key |
| --- | --- | --- |
| vMix output (replay and stinger) | IN 5 (Settings → vMix replay) | DSK 1 during the stinger |
| Endora scoreboard display output | IN 6 (Settings → Output → Scoreboard) | DSK 2, over every camera |

No extra HDMI output is needed for the stinger: it plays on the vMix output.

## vMix setup

- A **Replay** input (its title, number or key goes in Settings → vMix replay → Replay input).
- A black **Colour** input called `Black`. Endora puts it on the vMix output between replays, so the stinger plays over black and the ATEM key shows only the stinger.
- The stinger video in a vMix **Stinger** slot (1 by default), on a black background. Its cut point in vMix should match "Cover point" in Endora.
- vMix's TCP API is on port 8099 and needs no setup.

## Timing

Two numbers decide whether the cut is hidden:

- **vMix delay**: time from Endora's command until the vMix picture reaches the ATEM. Endora keys and cuts this much later.
- **Cover point**: time from the start of the stinger to the frame where it fills the screen.

Start with 80 ms and the stinger's own cut point, then adjust on the real gear (see HARDWARE_VALIDATION.md, section 5e).

## Safety

- If the ATEM operator cuts Program away from the vMix input during a replay, Endora stops the cycle and does not cut back.
- A pause shorter than "Ignore a pause" (300 ms) does not end the replay.
- A replay longer than "Longest replay" (30 s) goes back to live.
- If vMix disconnects during a replay, Endora stays and alerts (or goes back to live, if set).
- The emergency override (F12) stops every ATEM command from Endora.
- CUT TO REPLAY / BACK TO LIVE (Space / Enter, and the phone REPLAY / LIVE buttons) work at any time, with auto on or off.
