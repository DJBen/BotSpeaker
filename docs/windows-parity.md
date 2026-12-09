# Windows functional parity review

Baseline: `main` after macOS 0.9.3. This pass ports features that had shipped only
in the macOS app since the 0.5.6 parity review.

| Capability | Windows result |
| --- | --- |
| Manage Bots (unfinished bots across meetings, remove one or selected, 10-second refresh) | Added sidebar page |
| Import/export portable JSON meeting plans, saved library | Added; imported plans persist in `%APPDATA%\BotSpeaker\imported-meeting-plans.json` |
| Five- and four-person quick checks; release deep dive, incident workshop, customer research plans | Added to the library |
| Simultaneous speech groups (`overlapWithPrevious`) in Host in Recall.ai and CLI plans | Added; Skip skips the whole group |
| Any number of local speakers (**Play locally**) per Recall meeting | Replaces "Include this computer as speaker 1"; saved per plan |
| Recall-free local playback when every speaker is local | Added; no Recall key or meeting link needed |
| Turn preview with per-turn status/history and **Start here** | Added to the GUI; CLI `meeting-status` returns `turns` and `history`, `meeting-start --start-turn N` |
| Starting partway restores the most recent slide cue | Added |
| Ground-truth export (`gt_final.json`) | Added under `%APPDATA%\BotSpeaker\GroundTruth\` |
| Removing a bot that already left an ended meeting | Treated as removed, so quit and Remove all bots no longer block |
| Recall pagination keeps escaped cursors | Fixed |
| Zoom screen-share permission hint | Added on both platforms |
| Hosting actions stay visible while setup scrolls | Recall meeting actions are pinned to the bottom of the page |
| Paired-computer hosting for overlap or slide plans | Disabled with an explanation, as on macOS |

## Platform differences retained

- DirectMic, Sparkle and the menu-bar app remain macOS-only. Windows plays local
  speakers through the selected output (VB-CABLE); overlapping local speakers mix there.
- Windows did not migrate the former speaker-1 host checkbox or host name; select
  **Play locally** again.

## Verification

- All Windows projects build with the .NET 10 SDK (`-p:EnableWindowsTargeting=true` on macOS).
- `BotSpeaker.RecallTests` gained `ParityCoverage` (plans, overlap, start-turn,
  history, ground truth, departed-bot removal, active-only listing). The full suite,
  including the real CLI fixture, passed on macOS through a non-WPF harness; it has
  not yet been run on Windows.
- The WPF screens (Manage Bots, Recall meeting, import/export) compile but have not
  been exercised interactively on Windows.
- `scripts/test-macos-recall.sh` passes with the Zoom hint change.
