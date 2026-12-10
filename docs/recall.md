# Recall bot control

### Prepared meeting timing

Meeting playback keeps each speaker as a separate bot. Preparing the complete
script first removes synthesis delays between turns; a failed preparation stops
the run before any speech is dispatched. Stop cancels both active and prepared
jobs. This improves pacing but does not guarantee gapless audible transitions:
Recall's Output Audio endpoint has no documented future playback timestamp,
and API acceptance is not a playback-start acknowledgment.

For API clients, `POST /v1/recall/prepare` accepts the same speech fields as
`speak` except `at`, returning a job that becomes `prepared` without playing. Call
`POST /v1/recall/dispatch` with its `id` to release it, or `cancel` to discard it.
Prepared jobs use clip duration plus any requested `interval`, without the
standalone command's two-second guard. Job status includes `durationSeconds`,
`dispatchStartedAt`, `acceptedAt`, and `estimatedEndAt`; these describe local
dispatch and estimates, not measured audio in the meeting. These actions are available on both platforms in the current source.

Use `botspeaker-cli recall` on Windows or `botspeaker recall` on macOS. The CLI
talks to the local app, which owns bot requests and speech schedules. The Recall
Bot sidebar entry appears before Remote Mode; the same controls are available
there without a terminal.

## Configure

```sh
botspeaker recall configure --region us-east-1
```

The app reads `RECALL_API_KEY`, with `RECALL_AI_API_KEY` as a compatibility alias.
Windows checks both the current process and persistent user environment. macOS
reads the app's launch environment; the CLI can import its shell environment
into the app with `recall configure`. Finder-launched apps do not generally inherit
shell exports. Keys entered through the GUI or CLI are saved in Windows DPAPI or
macOS Keychain, and saved keys take precedence over environment values.

Without an environment key, `configure` accepts a hidden interactive prompt or
`--key-stdin` for piped input. Keys never appear in status responses. Choose the
region belonging to your Recall workspace: `us-east-1` (default), `us-west-2`,
`eu-central-1`, or `ap-northeast-1`. A read-only API call validates the key and
region before saving.

Recall is optional during onboarding. With no configured key, the Recall page
shows setup before its control plane. When either environment variable or a saved
key is present, it hides the key/region form and opens the controls directly.
Both fields remain available under **Settings → Recall**.

## Bots and status

```sh
botspeaker recall list --json
botspeaker recall status --json
botspeaker recall add "https://teams.live.com/meet/..." --name "Speaker One"
botspeaker recall remove BOT_ID
```

`list` returns every paginated bot with its latest status and meeting ID.
The GUI starts with a meeting setup screen. Enter a URL or ID and select Continue;
The last confirmed meeting is remembered and prefilled on the next app launch.
Change meeting returns to setup. Add bot opens a name and voice prompt, defaulting to a random available voice whose name is not already used by an unfinished bot in the meeting. Add 5 bots opens five editable name and voice rows, using different voice names when available. Both options use only the speaker name (for example, Alice), omitting descriptive voice suffixes while keeping the matching voice selected. If voices run out, names receive numeric suffixes; without a voice catalog, names default to BotSpeaker with numeric suffixes. Each bot keeps its selected speech voice when switching speakers. Batch creation reports individual failures and keeps successfully added bots. These actions sit alongside Refresh
and Remove in the action row.
The GUI uses a compact grid scoped to the selected meeting URL or ID and hides
bots whose status is `done`. Known meeting IDs can also add bots: the app resolves their join URL and passcode
from Recall history, including completed bots. An unknown ID needs its invite link
once; the app does not guess the platform or passcode.
Choose an ElevenLabs voice from the dropdown; selected bots receive an editable
greeting with a random three-paragraph sample. Edited drafts are retained per bot while
the view is open. Use Now or the local date/time selector to dispatch speech, and
the repeat counter or adjacent Loop toggle to repeat it. `status` returns local
configuration and speech jobs. The GUI refreshes bots every 10 seconds while its meeting controls are open,
and supports manual refresh. Overlapping requests are skipped. Bots must be admitted from the
meeting lobby where required. `remove` asks the bot to leave and cancels its local
pending speech jobs. If Recall rejects the request because the bot has
already left an ended meeting, removal succeeds. It does not delete recordings or
meeting history.

## Screen sharing

On macOS and Windows, click **Choose image…** in the Screen share panel and select
a PNG or JPEG from your computer. Check the thumbnail and filename, then click
**Share image** once the presenting bot has joined. Choose another image to switch
slides, or click **Use preset** to return to the bundled decks.

Select a bot on **Recall Bot** and choose a **Slide preset**. Harbor Cycle, Night Sky, Gallery After Hours, and Juniper Coffee each have eight slides. Changing presets selects slide 1. On macOS, click a thumbnail to select it, then choose **Share slide** or **Stop sharing**.
In **Host in Recall.ai**, the screen-share panel provides a presenting-bot picker
and stays available during preparation and live turn playback. On macOS you can
preview and select a slide from the initial meeting setup, even before bots join. The local host is excluded because this feature presents from a
remote Recall bot. Start is available once the bot is in the call; the meeting
host must allow it to present.

```sh
botspeaker recall screenshare-start BOT_ID --preset night-sky --slide 3
botspeaker recall screenshare-stop BOT_ID
botspeaker recall status --json
```

Use `botspeaker-cli` on Windows. Both commands also work for speaker bots in
app-owned CLI meeting plans, independently of speech preparation, dispatch,
skip, and stop. Stop sharing leaves the bot joined and does not cancel speech.
Repeat the start command with another slide number to present it. Preset IDs are `harbor-cycle`, `night-sky`, `gallery-after-hours`, and `juniper-coffee`. A preset alone shares its first slide. A slide alone uses Harbor Cycle. Without either option,
the default content is a bundled 1280×720 JPEG test card; no hosted page, desktop
capture permission, or additional presenter bot is needed.

The authenticated loopback API exposes `POST /v1/recall/screenshare-start` and
`POST /v1/recall/screenshare-stop`, each accepting `{"botId": "BOT_UUID"}`.
The start request also accepts an optional string `preset` and integer `slide` from 1 to 8.
They call Recall's [JPEG screenshare endpoint](https://docs.recall.ai/reference/bot_output_screenshare_create)
using POST and DELETE respectively. Status includes a `screenshares` array;
action responses contain `screenshare` with `botId`, `region`, `state`, and an
`updatedAt` timestamp after success. States are `starting`, `stopping`,
`start_accepted`, `stop_accepted`, or `failed` (with `error`). These reflect local
requests and API acceptance, **not measured visibility in the meeting**. External
changes to sharing and app restarts are not tracked. Removal clears local sharing
state after success. An in-flight control request blocks another share/removal
request for that bot and changes to Recall configuration; failed requests can
be retried. App shutdown waits for in-flight bot control requests.

These actions require an app process running on the same machine as the CLI.
A service elsewhere can call Recall directly through its own authenticated
backend; the app's control server remains bound to loopback.

Dynamic webpages and animations should use a dedicated Output Media presenter:
Recall's [Output Media](https://docs.recall.ai/docs/stream-media) conflicts with
the automatic audio configuration and clip endpoint used by existing speech bots.

## Speech

```sh
botspeaker recall speak BOT_ID "Hello from Speaker One"
botspeaker recall speak BOT_ID "First turn" --at +30
botspeaker recall speak OTHER_BOT_ID "Second turn" --at +45
botspeaker recall speak BOT_ID "Scheduled announcement" --at "2027-01-01T09:00:00-08:00"
botspeaker recall speak BOT_ID --file script.txt --voice ELEVENLABS_VOICE_ID --repeat 3 --interval 5
botspeaker recall speak BOT_ID "Repeating announcement" --loop --interval 10
botspeaker recall cancel JOB_ID
```

Replace the timestamp example with a future time within 30 days. `--at` accepts
`now` (default), `+SECONDS` relative to submission, or ISO 8601 with a timezone.
`--file -` reads speech text from stdin. Voice IDs override the selected app voice;
generation uses the existing ElevenLabs key, selected model, and audio cache.
Each job generates its MP3 once, before the scheduled dispatch, and reuses it for
repeats. `--interval` adds silence after the estimated clip duration and a two-second
buffer. Use either `--repeat N` (total sends) or `--loop` (until cancelled).

Jobs for one bot dispatch in due-time order, with submission order breaking ties;
other bots can run concurrently. A looping job holds that bot's queue until
cancelled. For multiple bots speaking in turns, give each a distinct timestamp
and leave enough time for the previous clip and Recall's playback latency.

### Timing and lifecycle

- Keep the app running and the computer awake. CLI exit is safe, but schedules
  are in memory and do not survive app quit/restart. Sleep, slow synthesis, or an
  occupied bot queue can delay dispatch; overdue pending jobs run when available.
- Times control **API dispatch**, not exact audible playback. Recall's clip API
  has no playback-ended acknowledgement. `finished_dispatching` means all API
  sends succeeded and estimated playback time elapsed, not verified meeting audio.
- Cancellation prevents future sends. It cannot retract an accepted clip; an
  interrupted HTTP request may already have reached Recall. Mutating requests
  are not automatically retried to avoid duplicate bots or duplicate speech.
- Bots created here enable automatic audio output with a short silent MP3.
  Existing bots need compatible `automatic_audio_output` configuration and must
  be in a state that permits audio output.
- Clips are limited to 1,835,008 base64 characters (about 85 seconds at the current
  ElevenLabs output bitrate). Split longer speech into shorter jobs.

This feature is a controller for prerecorded meeting announcements/tests. For
continuous conversational agents or precise playback feedback, use Recall's
[Output Media](https://docs.recall.ai/docs/stream-media) with a hosted player and
completion callbacks. The short-clip implementation uses
[Output Audio](https://docs.recall.ai/reference/bot_output_audio_create).

## Local control API

### Recall CLI controls

Windows 0.5.5 and the current macOS source support meeting-scoped cleanup, Teams invitations, prepared speech,
and app-owned meeting plans:

```powershell
botspeaker-cli recall add "939 683 252 925 1" --passcode CODE --name "Speaker One"
Get-Clipboard -Raw | botspeaker-cli recall add --file - --name "Speaker One"
botspeaker-cli recall list --meeting MEETING_URL_OR_ID
botspeaker-cli recall remove-all --meeting MEETING_URL_OR_ID
botspeaker-cli recall prepare BOT_ID "Hello" --voice VOICE_ID --wait
botspeaker-cli recall dispatch JOB_ID --wait
botspeaker-cli recall wait JOB_ID --timeout 600
```

`add --file invite.txt` also accepts a full Teams invitation. `remove-all`
requires a meeting scope, skips finished/failed bots, stops CLI plans using the
removed bots, and cancels their pending speech. It reports each removal failure,
continues with the other bots, and exits nonzero on partial failure. It leaves
recordings and meeting history intact.

Create `plan.json` using bot IDs from `add` or `list` and ElevenLabs voice IDs:

```json
{
  "turns": [
    {"botId": "BOT_UUID_1", "voice": "VOICE_ID_1", "text": "First speaker."},
    {"botId": "BOT_UUID_2", "voice": "VOICE_ID_2", "text": "Second speaker."}
  ]
}
```

```powershell
botspeaker-cli recall meeting-create --file plan.json
botspeaker-cli recall meeting-start PLAN_ID
botspeaker-cli recall meeting-status PLAN_ID
botspeaker-cli recall meeting-skip PLAN_ID
botspeaker-cli recall meeting-stop PLAN_ID
botspeaker-cli recall meeting-wait PLAN_ID --timeout 600
```

Plans contain 1–450 turns. Admit all bots before starting; each must be
`in_call_recording`. All clips prepare before playback. A bot cannot participate
in two active CLI plans. Status reports `starting`, `preparing`, `running`,
`finished`, `stopped`, or `failed`, with a zero-based `turnIndex` (-1 before
preparation) and `turnCount`. Starting a completed or stopped plan restarts it
from the first turn. Stop cancels remaining work but leaves bots joined; use
`remove-all` to make them leave. Skip applies to the current playing turn.

`speak`, `prepare`, `dispatch`, and `meeting-start` support `--wait` and
`--timeout SECONDS` (default 600). Failure, cancellation, or timeout exits
nonzero. Timeout stops waiting; app-owned work continues. `prepare --wait`
waits until the clip is ready; speech/dispatch waits use estimated completion.

These CLI plans are separate from sidebar orchestration sessions. Their state
survives CLI exit, but not app restart. `recall status` includes all CLI plans
under `meetings`. Use `botspeaker` in place of `botspeaker-cli` on macOS.

### Routes

All routes use the existing authenticated loopback control server:
`POST /v1/recall/{configure|status|list|add|remove|speak|cancel}`.

`speak` takes `{botId, text, at?, voice?, loop?, repeat?, interval?}` and returns
`{ok, job}`. `cancel` takes `{id}`; `remove` takes `{botId}`; `add` takes
`{meetingUrl, name?}`; `configure` takes `{apiKey?, region?}`. Status includes
`configured`, `region`, and `jobs`. CLI output is JSON for all Recall actions.

Both platforms also support `prepare`, `dispatch`, `remove-all`, `meeting-create`,
`meeting-start`, `meeting-status`, `meeting-skip`, and `meeting-stop` under the
same route prefix. On Windows, `list` accepts `{meetingId?, all?}` and returns
only bots still in a call unless `all` is true (CLI: `recall list --all`); `remove-all` requires
`{meetingId}`; `add` also accepts `passcode`. `meeting-create` takes the JSON
plan above; other meeting actions take `{id}`. `wait` and `meeting-wait` are
CLI polling operations, not separate API routes.

## Validation

On macOS, run `scripts/test-macos-recall.sh` for the production controller and
CLI tests with mocked HTTP, synthesis, and credentials. Run
`scripts/test-macos-voices.sh` for the voice-selection regression suite.
No paid API calls or real meetings are used by these tests.


```powershell
dotnet build Windows/BotSpeaker/BotSpeaker.csproj
dotnet build Windows/BotSpeakerCli/BotSpeakerCli.csproj
dotnet run --project Windows/BotSpeaker.RecallTests/BotSpeaker.RecallTests.csproj
```

The tests replace paid speech generation, credential storage, and remote HTTP.
They exercise the production Windows controller's pagination, validation,
ordering, repeats, cancellation, removal, and error handling. They also run the
real Windows CLI against an isolated local HTTP fixture to check request bodies,
invitation files/stdin, waits, validation, and exit codes, and exercise meeting
startup, stop, skip, failure, and cleanup without joining real calls.

## Orchestrated meetings

Choose **Host in Recall.ai** beside **Host this transcript** on an orchestrated script. The flow remembers the meeting link, then offers one bot per configured speaker. Set names and voices before adding bots; each bot joins with that speaker's name. Remove and re-add a bot to change its meeting display name. Bot status refreshes every ten seconds while the setup is visible.

Choose **Arrange turns** to add any missing speaker bots automatically and open the turn preview. Existing bots are reused; if an addition fails, successful additions are retained for retry. The preview shows each bot status and lets you edit speech, assign speakers, reorder, add, or remove turns. **Start meeting** requires all bots to be in `in_call_recording`. On both platforms, all turn audio is synthesized and loaded before the first dispatch. Turns then advance after the previous clip's measured duration, with no added two-second pause and no synthesis between speakers. The preparation screen remains cancellable. This is estimated playback pacing, not a remote playback acknowledgment. There is no schedule/repeat UI in this flow. A failed turn stops subsequent turns. **Stop meeting** cancels the current local speech job and remaining turns; audio already sent may finish. Bots stay in the call until removed from **Back to bots**.

Navigation preserves each template’s plan and active run for this app session. Return via **Host in Recall.ai** on an orchestrated script. To choose a different script or meeting, remove the speaker bots, choose **Change meeting**, then **Back to scripts** (Back on macOS). Plans and active speech do not survive app shutdown.

During a Recall meeting, **Skip turn** cancels the current local job and advances to the next turn. It does not stop the run. Audio already accepted by Recall cannot be retracted and may finish over the next speaker. Individual Add bot buttons are omitted from orchestration setup; **Arrange turns** adds all missing bots, while Remove bot remains available for bots already added.

Step 2 also offers **Remove all bots** for all speaker bots in the current orchestration. Successful removals clear their mappings; failures remain available for retry. Names, voices, and turns are retained, and **Arrange turns** can add the bots again.

On macOS, explicit Quit (including Cmd-Q and the menu-bar Quit button) confirms
when work is active, cancels pending speech, leaves/closes remote sessions, and
removes sidebar orchestration speaker bots. Cleanup failures keep the app open
for retry. Bots that Recall reports as already out of their call count as
removed, so expired meetings do not block Quit or Sparkle updates. Closing a macOS
window still leaves the menu-bar app running.
Standalone Recall bots and bots supplied to CLI plans remain joined until removed;
quit cancels their pending local jobs. Plans and jobs are not restored after exit.

### Include this computer and export ground truth

In **Host in Recall.ai**, enter the meeting invitation, then select **Play locally**
for each speaker that should use this computer. You can select none, one, several,
or all speakers, including speakers other than speaker 1. Each keeps their own
editable name and ElevenLabs voice. Only unselected speakers receive Recall bots;
a five-person script with two local speakers invites three bots.

When every speaker is local, the meeting link, Teams passcode, and Recall configuration
are unnecessary and hidden. Choose **Continue to speakers**, confirm names and voices,
then **Arrange turns** and **Start playback**. This mode does not contact Recall or
create bots; ElevenLabs credentials are still needed to synthesize speech. Ground-truth
exports use a unique local run ID instead of a conferencing meeting ID.

Local speaker assignments are saved per meeting plan. Existing speaker-1
host selections and host names migrate automatically. To change assignments after
inviting bots, remove the bots and choose **Change meeting**.

On Windows, assignments made with the former **Include this computer as speaker 1**
option are not migrated; select **Play locally** again.

Local turns use the audio destination selected in Settings, including DirectMic.
On Windows, select **CABLE Input** in BotSpeaker and **CABLE Output** as the meeting
microphone; overlapping local speakers mix on that output.
There is no separate per-meeting audio destination override.
Route that virtual device into the meeting microphone and unmute the host. All
clips prepare before any turn plays. Overlapping local speakers require a virtual
output such as BlackHole; DirectMic supports sequential local speakers, and the
app rejects simultaneous local turns on DirectMic before playback. The **Five-person
release check** and **Four-person sprint check** scenarios use short turns
alternating speaker 1 with other attendees.

Enable **Produce ground truth after the meeting** to save a `gt_final.json`
automatically after successful completion. **Reveal ground truth artifact** opens
its location under `~/Library/Application Support/BotSpeaker/GroundTruth/<run UUID>/`
(`%APPDATA%\BotSpeaker\GroundTruth\<run UUID>\` on Windows).
The `gt_final_v1` payload contains the meeting ID, roster, stable seat-based speaker
keys, `recorder` flag for each local speaker, scripted text (without bracketed
voice directions), and millisecond turn intervals. Duplicate display names retain distinct speaker keys.
Stopped or failed runs do not produce a final artifact; skipped turns are omitted.

These are orchestration estimates, not human-reviewed or recording-aligned truth.
The `timing.origin` is the first turn's dispatch reference in UTC. Local starts use
the player's start time; remote starts use Recall's audio acceptance time and clip
duration. Recall cannot confirm when remote audio becomes audible. Align timestamps
with the target recording and verify spoken text before using this artifact for
attribution scoring. The meeting ID is the conferencing ID, not an external
recorder's internal meeting UUID; update it to that UUID when importing if needed.

## Windows host participation

In **Host in Recall.ai**, select **Play locally** for each speaker that should use this PC (see above). An N-person script with one local speaker invites N−1 Recall bots. Set BotSpeaker output to **CABLE Input**, system default recording device and meeting microphone to **CABLE Output**, then unmute the host. Leave the meeting speaker on your headphones or speakers.

Both app and CLI meeting plans support automatic slide changes. See [scripted slide cues and the four deck meetings](meeting-plans.md#meetings-with-automatic-slides).

Windows CLI plans accept `"botId": "local"` for host turns. For an existing bot-only plan, `botspeaker-cli recall meeting-create --file plan.json --include-host` converts every turn belonging to the first turn’s speaker to local. Invite only the remaining speakers’ bots. Both paths prepare every clip before playback and preserve the turn order. Stop and skip stop local playback; remote audio already sent may finish.

After each meeting, including failed or interrupted runs, remove its bots with `botspeaker-cli recall remove-all --meeting MEETING_URL` and verify a meeting-scoped list has no active bots. Stopping a plan alone leaves its bots joined.
