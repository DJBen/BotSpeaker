# BotSpeaker

BotSpeaker simulates multi-person meetings with scripted speakers and distinct ElevenLabs voices. Use Recall.ai bots, pair Macs and Windows PCs, or send speech from one computer into a meeting through a virtual microphone.

![BotSpeaker on macOS: the expanded four-speaker launch-readiness meeting](docs/screenshots/launch-readiness.png)

The macOS app is a native SwiftUI desktop app with bundled **DirectMic** routing. The Windows app uses WPF and supports [VB-Audio Virtual Cable](https://vb-audio.com/Cable/). Both include a command-line interface for scripts and agents.

## Download

[Download the latest BotSpeaker builds from GitHub Releases](https://github.com/DJBen/BotSpeaker/releases).

- **macOS 14 or later:** [`BotSpeaker-0.9.3-universal.dmg`](https://github.com/DJBen/BotSpeaker/releases/tag/0.9.3), signed with Developer ID and notarized by Apple. Supports Apple Silicon and Intel; includes the DirectMic driver and installer.
- **macOS command line tool** (optional, for scripts and LLM agents): install or update it with one line. The command below installs the signed macOS 0.9.3 binary. The version is pinned to this macOS release.

  ```sh
  curl -fsSL https://raw.githubusercontent.com/DJBen/BotSpeaker/main/scripts/install-cli.sh | bash -s -- --version 0.9.3
  ```
- **Windows 10/11 x64:** [BotSpeaker installer](https://github.com/DJBen/BotSpeaker/releases/latest/download/BotSpeaker.Windows-win-Setup.exe) (latest release), with host participation, automatic update downloads and Desktop/Start menu shortcuts. Existing portable users should install once. A portable ZIP is also on the [latest release](https://github.com/DJBen/BotSpeaker/releases/latest) for manual updates. Follow the [recommended Windows setup](Windows/README.md#recommended-setup-095-and-later) for VB-Cable and microphone routing. Both are self-contained and currently unsigned, so Windows SmartScreen may warn on first launch.
- **Windows command line tool** `botspeaker-cli` (optional, for scripts and LLM agents; needs the Windows app from 0.4.1 or later): install or update it with one line in PowerShell.

  ```powershell
  irm https://raw.githubusercontent.com/DJBen/BotSpeaker/main/scripts/install-cli.ps1 | iex
  ```

The repository and its release downloads are public.

## Meeting workflows

- **Recall.ai bots:** paste a meeting URL or Teams invitation, assign names and voices, prepare the conversation, and run it with individual speaker bots. **Manage Bots** lists unfinished bots across meetings.
- **Paired computers:** choose **Host Meeting**, pair attendees using the host code, prepare each speaker, and control turn handoffs from the host. Macs and Windows PCs can participate together.
- **Local speech:** use **Speak**, a saved script, or the CLI to play text or recorded audio. On macOS, route speech directly to DirectMic; on Windows, use a virtual audio cable.

![BotSpeaker on macOS: ad hoc speech controls](docs/screenshots/speak.png)

## Scripts and playback

**Library open house** is a 15-person orchestrated meeting on macOS and Windows. Each participant speaks twice across 30 sequential turns as a library team moves a rainy-day event indoors.

The built-in library includes short release and sprint checks, an API incident review, a performance-review 1:1, and the four-speaker **AI meeting assistant launch readiness** conversation. The launch review now has **21 turns**, with about **50% more spoken words** and utterances ranging from quick acknowledgments to extended explanations. Actual duration depends on the selected voices and speech model.

On macOS and Windows, import and export reusable JSON meeting plans. Three longer five-speaker examples cover release readiness, incident recovery, and customer research, including simultaneous speech groups for Recall.ai. See the [meeting plan guide](docs/meeting-plans.md).

- Every built-in meeting starts with a diverse cast of realistic names. Customize names and voices per meeting; your choices, including the Recall host name and host routing options, return after restarting the macOS app.
- Choose speaker names and voices, preview scripts, and prepare audio before starting.
- Play, pause, stop, seek, and follow highlighted text; repeat ad hoc speech or audio a fixed number of times or until stopped.
- Reuse cached speech for unchanged text, voice, and model combinations.
- Select Flash v2 (English-only, the default) or Eleven v3 in Settings. Built-in conversations use plain spoken text compatible with both models.
- Start or stop a bot's test screen share and export timestamped ground truth for meeting evaluation.
- Control the running app through the CLI or its authenticated loopback HTTP API.

macOS releases are signed, notarized, and update through Sparkle. Windows installer releases use Velopack; portable ZIP builds update manually. API keys are stored using the macOS Keychain or Windows DPAPI.

## Runtime requirements

- An ElevenLabs API key
- **macOS:** macOS 14 or later. Use bundled DirectMic or a virtual audio loopback device such as BlackHole to feed local speech into a meeting microphone.
- **Windows:** Windows 10/11 x64; [VB-Audio Virtual Cable](https://vb-audio.com/Cable/) or another virtual audio device for local microphone routing
- **Recall.ai bots:** a Recall API key; speech goes directly to the bot without a local virtual audio driver

DirectMic installation requires administrator authorization and briefly interrupts all Mac audio. End calls and recordings before installing. See the Mac setup steps below or the [DirectMic setup guide](docs/directmic.md).

## Build from source

### macOS

Requires Xcode 16 or later.

Open [`macOS/BotSpeaker.xcodeproj`](macOS/BotSpeaker.xcodeproj) in Xcode, select the **BotSpeaker** scheme, and press Run.

To build from the repository root:

```sh
xcodebuild \
  -project macOS/BotSpeaker.xcodeproj \
  -scheme BotSpeaker \
  -configuration Debug \
  build
```

On first launch, enter an ElevenLabs API key. BotSpeaker validates the key and stores it in the macOS Keychain.

### Windows

Requires the .NET 10 SDK. See the [Windows build and setup guide](Windows/README.md), or run:

```powershell
dotnet run --project Windows/BotSpeaker
```

The Windows app encrypts the API key with Windows DPAPI for the current user.

## Route speech into a meeting

### macOS: bundled DirectMic

Use DirectMic when this Mac provides the host voice in a Recall.ai orchestrated meeting.

1. Install the latest BotSpeaker Mac release and configure your ElevenLabs and Recall.ai API keys.
2. Choose an orchestrated script and **Host in Recall.ai**.
3. Enable **Include this computer as speaker 1**, then **Send host speech directly to DirectMic**.
4. Choose **Install DirectMic…** and follow the administrator authorization prompt. The driver is bundled with the app.
5. In Teams, Zoom, Google Meet, or your meeting app, select **DirectMic** as the microphone. Reopen the meeting app if it is not listed yet.
6. Assign voices, arrange the turns, admit the Recall bots, and start the meeting.

Host speech enters the microphone directly, without playing through a speaker or loopback output. See [DirectMic setup](docs/directmic.md) for installation and removal details.

### macOS: other local playback workflows

The **Speak** page, **Myself** on the Recall page, ordinary script playback, CLI `speak`/`play-audio`, and paired-machine orchestration use **Settings → Audio routing → Audio destination**. Select **DirectMic** there, then select **DirectMic** as the microphone in your meeting app. You can install the bundled driver from Settings.

Alternatively, use a separate loopback device such as [BlackHole 2ch](https://existential.audio/blackhole/): select it as BotSpeaker’s audio destination and as the meeting app’s microphone. This is an optional setup for those workflows.

### Windows

1. Install VB-Audio Virtual Cable and reboot if requested.
2. Keep **CABLE Input** as BotSpeaker's output device and **Keep local speech off system audio** on.
3. Make **CABLE Output** the Windows default microphone (**Settings → Make … the Default Microphone** or `botspeaker-cli routing default-mic "CABLE Output"`) and select it in Teams, Zoom, Meet, or another meeting app.
4. Run **Check Routing** (`botspeaker-cli routing check`), then select a script and ElevenLabs voice and press **Play**.

This keeps local speech on the microphone only, so notetakers such as Wispr Flow never record it as system audio. See the [recommended Windows setup](Windows/README.md#recommended-setup-095-and-later) for the full steps, and [Windows/README.md](Windows/README.md) for monitoring and storage details.

## Orchestrate multiple machines

Choose a template under **Orchestrated meeting** in the script sidebar. The
built-in scenarios include a four-person AI assistant launch review and a
three-person API latency incident review, plus a two-person performance-review
1:1. The main window first shows the shared
script preview plus a name and ElevenLabs voice picker for each speaker. Each
template starts with distinct gender-matched voices when the ElevenLabs catalog
provides them; the three-person incident review defaults to male, female, male.
Choose **Host Meeting** in the main app title bar first. BotSpeaker creates one
remote group and replaces that button with its stable six-character code. Remote
participants choose **Remote Mode** at the top of the sidebar and enter that code
once; they do not need to select the same transcript. The host then opens any
entry under **Orchestrated meeting** and chooses **Use This Script**.
Macs and Windows PCs interoperate freely in the same group — either platform can
host. The host orders the paired devices and chooses **Prepare Speakers** to
distribute the resolved script and voice assignments. Each client generates and
caches all assigned paragraphs asynchronously; once every client is fully ready,
the host starts the session and BotSpeaker hands turns between laptops
automatically. The code is owned by the title bar, not a script, and is not shown
inside individual meeting runs. When a run completes, clients remain paired while
the host selects another orchestrated script; transient disconnects and app
restarts restore the same membership. The host can export a JSON transcript with exact per-speaker
playback and server-received timestamps, while **Leave** or **Disconnect** ends
the durable group explicitly.

Each participating machine needs its own ElevenLabs API key and virtual-audio
output configuration. The host chooses every voice and the meeting script. See the
[meeting orchestration guide](docs/orchestration.md) for setup, privacy, protocol,
and transcript details.

## Use Recall.ai meeting bots

Open **Recall.ai Bots** in the sidebar to configure your Recall key and join a
meeting. Paste the full Teams invitation, including its meeting ID
and passcode, or enter a join URL. An existing key appears masked during
onboarding; choose **Change** to replace it.

On macOS and Windows, **Manage Bots** in the sidebar lists unfinished Recall bots across all meetings in the configured workspace and region. It includes bots stuck joining or waiting for admission, hides bots that have left, and lets you remove individual or selected bots without choosing a meeting. The list refreshes automatically every ten seconds.

On macOS and Windows, **Import Meeting Plan…** under **Orchestrated meeting** adds reusable JSON scripts to the sidebar. **Export Plan…** saves a script for editing or sharing. Three longer five-speaker samples include varied turn lengths and simultaneous speech groups through Recall.ai. See the [meeting plan format and examples](docs/meeting-plans.md).

For a scripted conversation, choose **Host in Recall.ai** on an orchestrated
script, assign speaker names and voices, and choose **Arrange turns**. Admit
the bots from the meeting lobby before starting. Both platforms prepare every turn’s
audio before playback. Returning to the same sidebar item preserves progress
for the current app session. After stopping or finishing, use **Remove all bots**
to make the speaker bots leave.

See the [Recall guide](docs/recall.md) for setup, timing, and lifecycle details.

## Drive it from the command line or an agent

The `botspeaker` CLI (macOS) and `botspeaker-cli` (Windows) drive the running
app from a shell: speak arbitrary text on this machine or on any Mac or Windows
PC paired to the meeting this machine hosts, play recorded audio files, choose
voices and outputs, and host or join meetings. Ad hoc speech is independent of
the orchestrated script but shares its ElevenLabs synthesis, cache, and
virtual-audio output, so a machine set up for meetings needs nothing extra.

### Install

Install or update with the one-liners under [Download](#download). On macOS the
binary goes to `/usr/local/bin` (or `~/.local/bin`); pass `--dest DIR`,
`--version 0.4.3`, or `--source` to build from a checkout. The CLI is a thin
client: if the app is not running, it launches it in the background and waits
up to 20 seconds. Set `BOTSPEAKER_NO_LAUNCH=1` to fail instead, or
`BOTSPEAKER_APP=/path/to/BotSpeaker.app` to launch a specific copy.

The app updates itself through Sparkle, and when it gets ahead of the CLI every
command prints a `note:` reminder. On macOS run `botspeaker upgrade`
(`--check` only reports); Windows standalone builds also support `upgrade`.

### Commands

Replace `botspeaker` with `botspeaker-cli` on Windows; every subcommand and flag
is otherwise identical.

```sh
botspeaker status                            # app, output, voice, session, active speech
botspeaker speak "Hello from this Mac"       # play locally, return immediately with a request ID
botspeaker speak --wait "Hello"              # block until playback finishes; exit 0 only on success
botspeaker speak --voice "Rachel" "Hi"       # voice by name or ElevenLabs voice ID
botspeaker speak --loop "On a cycle"         # repeat until `botspeaker stop`
botspeaker speak --repeat 3 --wait "Thrice"  # play a fixed number of times
echo "long text" | botspeaker speak          # text from stdin (or --file path, --file -)
botspeaker play-audio --wait clip.mp3        # play a recorded file (mp3, wav, m4a, aiff, flac, ...) locally
botspeaker play-audio --loop jingle.wav      # same --loop / --repeat N as speak
botspeaker targets                           # "local" plus attendees paired to the meeting this machine hosts
botspeaker speak --target "Sihao's Mac" --wait "Hello from the host"
botspeaker requests                          # recent requests with status
botspeaker wait <request-id>                 # follow a request started without --wait
botspeaker stop [<request-id>]               # cancel one request, or all queued/playing speech
botspeaker voices [--refresh] [--select NAME]
botspeaker models                           # show available models and the saved selection
botspeaker models --select eleven_flash_v2  # Flash v2 (English-only, default)
botspeaker models --select eleven_v3        # Eleven v3, with expressive audio tags
botspeaker outputs [--select "OUTPUT_DEVICE_NAME"]
botspeaker host [--name NAME]                # start hosting; prints the pairing code
botspeaker join ABC123 [--name NAME]         # pair this machine to a host
botspeaker leave
botspeaker upgrade [--check]                 # upgrade the standalone CLI
botspeaker --version
```

Add `--json` after the subcommand for machine-readable output. Exit codes:
`0` success, `1` the app rejected or failed the request, `2` the app could not
be launched or reached, or the token was rejected.

On macOS, **Settings → ElevenLabs** puts the saved model and default voice
together. The **Speak** page shows the active model and lets you override the
voice for one request. Both models use the same account voice list; changing
models keeps your selected voice, although its delivery can differ. For scripts,
prefer exact voice IDs; ambiguous names are rejected. See the
[voice and model guide](docs/cli.md#voices-and-models-on-macos).

### Remote playback

The CLI and the app share one session, so `botspeaker host` shows the pairing
code in the app and a machine that joins through **Remote Mode** appears in
`botspeaker targets`. Only the host can target other machines. Remote requests
travel through Firestore, play with the attendee's own ElevenLabs key and
output, and report `completed`, `failed`, or `cancelled` back to the host.
Audio files play locally only. A scripted meeting turn always preempts ad hoc
speech on the machine it is assigned to.

### HTTP API and agents

The app exposes the same functions over a loopback HTTP API. The URL and
per-launch bearer token are in `control.json` under the app's Application
Support folder on macOS or `%APPDATA%\BotSpeaker` on Windows. Endpoints
include `/v1/status`, `/v1/speak`, `/v1/play-audio`, `/v1/speech`, `/v1/targets`,
`/v1/voices`, `/v1/outputs`, and `/v1/session`.

`cli/skills/botspeaker/SKILL.md` is a drop-in skill for Claude Code and similar
agents; copy or symlink it to `~/.claude/skills/botspeaker/SKILL.md`. The
[CLI guide](docs/cli.md) has the full flag list, environment overrides, the
request JSON shape, every endpoint, and the Windows differences.


### Recall CLI

These commands are available in Windows 0.5.5 and macOS 0.5.6.
Use `botspeaker` in place of `botspeaker-cli` on macOS. All Recall
commands return JSON. Replace the example IDs with values returned by `add`,
`prepare`, or `meeting-create`.

```powershell
botspeaker-cli recall configure --region us-east-1
Get-Clipboard -Raw | botspeaker-cli recall add --file - --name "Speaker One"
botspeaker-cli recall add "123 456 789 012 3" --passcode CODE --name "Speaker Two"
botspeaker-cli recall list --meeting "123 456 789 012 3"
botspeaker-cli recall speak BOT_ID "Hello" --voice VOICE_ID --wait
botspeaker-cli recall prepare BOT_ID "Next turn" --voice VOICE_ID --wait
botspeaker-cli recall dispatch JOB_ID --wait
botspeaker-cli recall screenshare-start BOT_ID
botspeaker-cli recall screenshare-stop BOT_ID
botspeaker-cli recall remove-all --meeting "123 456 789 012 3"
```

For multi-speaker playback, create a JSON plan with a `turns` array containing
`botId`, `voice`, and `text` for each turn:

```powershell
botspeaker-cli recall meeting-create --file plan.json
botspeaker-cli recall meeting-start PLAN_ID
# After stopping, restart at any one-based turn:
botspeaker-cli recall meeting-start PLAN_ID --start-turn 5
botspeaker-cli recall meeting-status PLAN_ID
botspeaker-cli recall meeting-skip PLAN_ID
botspeaker-cli recall meeting-stop PLAN_ID
botspeaker-cli recall meeting-wait PLAN_ID --timeout 600
```

CLI plans are separate from sidebar orchestration sessions. They survive CLI
exit but reset when the app quits. Stop leaves bots joined; `remove-all` requires
a meeting scope and makes its unfinished bots leave. Wait timeouts leave work
running in the app, and cancellation cannot retract audio already sent.
See the [Recall CLI reference](docs/recall.md#recall-cli-controls)
for the plan format, status fields, and failure handling.

## Project structure

```text
BotSpeaker/
├── README.md
├── cli/                        # `botspeaker` command-line tool (macOS) and the agent skill
├── docs/                       # CLI, orchestration guides
├── scripts/                    # Release packaging, publishing, CLI install
├── macOS/
│   ├── BotSpeaker.xcodeproj/
│   └── BotSpeaker/
└── Windows/
    ├── README.md
    ├── BotSpeaker/             # WPF app
    └── BotSpeakerCli/          # `botspeaker-cli.exe` command-line tool (Windows)
```

Generated MP3 and timing files are stored in the platform's user cache. API credentials are stored in macOS Keychain or encrypted with Windows DPAPI and are never written to the repository.

## Publish a release

BotSpeaker is configured for Apple Developer team `52RD2GH5DP`. A public macOS release requires:

- a Developer ID Application certificate for that team in the login keychain;
- an App Store Connect API key authorized to notarize software; and
- [`create-dmg`](https://github.com/sindresorhus/create-dmg), installed with `npm install --global create-dmg`.

Copy `.env.template` to `.env` and enter the API key ID, issuer ID, and base64-encoded `.p8` contents. The release script decodes the key into its temporary build directory with owner-only permissions and removes it when the command exits. The completed `.env` is ignored by Git.

Build, sign, notarize, staple, and validate a universal DMG locally with:

```sh
./scripts/release-macos.sh 0.2.0
```

The DMG and its SHA-256 checksum are written to `dist/`. To additionally create and push the version tag and attach both files to a GitHub Release, run:

```sh
./scripts/release-macos.sh 0.2.0 --publish-github
```

The same versioned GitHub Release is used for every platform. On the Windows release machine, build, package, and upload the self-contained exe and its checksum with:

```powershell
.\scripts\publish-windows-release.ps1 -Version 0.2.0 -AllowUnsigned
```

The script verifies matching app and CLI versions, publishes self-contained win-x64 builds, and creates portable ZIPs/checksums plus a Velopack installer, full update package, and feed under a fresh `dist/windows-<version>-<id>/` directory. The installer bundles the matching CLI. Pass `-BuildOnly` to build locally without publishing or changing tags; this also permits a dirty working tree. Pass `-CertificateThumbprint <sha1>` instead of `-AllowUnsigned` to sign the app, CLI, and Velopack installer/updater binaries; unsigned builds require the explicit flag. Publishing refuses a dirty working tree, a tag that does not match `HEAD`, and existing asset names. The update feed uploads after its packages. Either platform can create the shared release first; the other adds its artifacts afterward. See [Windows installation and update verification](Windows/README.md#install-and-update) for migration and testing.

The macOS publisher also builds, signs, and attaches the `botspeaker` CLI binary with its checksum, signs the DMG with BotSpeaker's Sparkle EdDSA key, and attaches `appcast.xml` to the GitHub Release. The Sparkle private key is stored in the login Keychain under Sparkle's default account (`ed25519`); the key was rotated for 0.2.0, so 0.1.x installs must update manually; preserve or securely export this key before moving release production to another Mac. Sparkle fetches updates anonymously from GitHub Releases, which works because the repository and its release assets are public.

On macOS and Windows, the local and Recall meeting screens keep a full turn preview visible during playback, with per-turn status and session history. After stopping, choose **Start here** beside any turn. Starting inside an overlap group begins with that turn and its following overlap partners. Earlier turns are not replayed. CLI `recall meeting-status PLAN_ID` returns the full `turns` preview and timestamped `history`; `meeting-start --start-turn N` uses the same one-based numbering. History is retained for the in-memory plan; Recall completion reflects estimated dispatch timing, not confirmed remote playback.
