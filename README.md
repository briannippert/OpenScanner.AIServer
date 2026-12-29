# OpenScanner.AIServer

A .NET Web API server that provides the AI features for [OpenScanner](https://github.com/briannippert/OpenScanner). Run it on a more powerful machine to offload this work from your Raspberry Pi:

- **Transcription:** Whisper speech-to-text for radio transmissions
- **Incident metadata:** call type, service, status and a summary, extracted from each transmission by a local LLM (Ollama)
- **Location lookup:** addresses, intersections and businesses, geocoded through the US Census and OpenStreetMap

Unlike a per-clip `whisper-cli` invocation, this server keeps models **resident in memory** by managing a pool of long-lived [`whisper-server`](https://github.com/ggerganov/whisper.cpp/tree/master/examples/server) processes. The first request for a model loads it; later requests reuse the warm process, and multiple clips can be transcribed concurrently.

> Formerly **OpenScanner.WhisperServer**. Existing installs are migrated automatically: running the
> installer replaces the old `openscanner-whisper` service with `openscanner-ai`.

**[See how a transmission is processed, step by step](https://briannippert.github.io/OpenScanner.AIServer/)**

## Contents

- [Quick start](#quick-start)
- [Connecting to OpenScanner](#connecting-to-openscanner)
- [Installer reference](#installer-reference)
- [Manual setup](#manual-setup)
- [Configuration](#configuration)
- [Settings web UI](#settings-web-ui)
- [Parakeet models](#parakeet-models)
- [Transcript correction](#transcript-correction)
- [API](#api)
- [How location lookup works](#how-location-lookup-works)
- [GPU memory: sharing a card between Whisper and the LLM](#gpu-memory-sharing-a-card-between-whisper-and-the-llm)
- [Development and testing](#development-and-testing)
- [License](#license)

## Quick start

You need a Debian-based Linux machine (Ubuntu or Debian, x86-64 or 64-bit ARM) with an NVIDIA GPU or a fast CPU. One command installs the latest release; there is nothing to clone or compile first:

```bash
curl -fsSL https://github.com/briannippert/OpenScanner.AIServer/releases/latest/download/install.sh | bash
```

Run it as your normal user. It asks for sudo when it needs it, and the service runs as that user.

The installer will:

1. Install the few system packages the server needs (ffmpeg, jq, and similar)
2. Download the release for your CPU architecture and verify its checksum
3. Prompt for a default transcription model, Whisper or [Parakeet](#parakeet-models) (pre-warmed at startup), and a port (default `8090`)
4. Install and start Ollama, and prompt for the metadata/address LLM (default `gemma4:e4b`)
5. Set up `whisper-server`: the prebuilt CPU build from the release, or a CUDA build compiled on the machine when an NVIDIA GPU is present (see [Whisper and the GPU](#whisper-and-the-gpu))
6. Download missing models, then verify that Whisper loads and the LLM produces structured JSON
7. Start the server as the `openscanner-ai` systemd service

Once it is running:

```bash
systemctl status openscanner-ai    # check status
journalctl -u openscanner-ai -f    # follow logs
```

### Updating

Run the same command again. It installs the latest release and keeps your settings, port, and models. The service keeps running on the old release until the new one is ready, and if the new release does not stay up, the previous one is put back.

### Updating

The server checks GitHub for a new release every 30 minutes and shows an **UPDATE** button in the web UI when there is one. Nothing is installed until you click **Update** on the **Software Update** page. The server then downloads the release, verifies it against the release's `SHA256SUMS`, and restarts into it; settings and models are kept. If the new release does not stay up, the previous one is restored and the page says so.

Re-running the quick-start command also updates, and is needed:

- once, on an install from before this feature, whose service cannot update itself yet;
- when a release moves to a newer whisper.cpp and this machine uses a `whisper-server` compiled on it (always the case with an NVIDIA GPU). The update page refuses the update and says so, because only the installer can rebuild it.

### Upgrading from a git-clone install

Earlier versions were built from a checkout by `scripts/install_service.sh`. The installer detects that kind of install and migrates it: it moves the Whisper models out of the checkout, carries over the port and any settings you changed in the checkout's `appsettings.json`, and replaces the service. Run the quick-start command, or run `./scripts/install_service.sh` from the old checkout, which now does the same thing. Afterwards the checkout is no longer used and can be deleted.

If the migration fails partway, the models are moved back and the old service is restarted.

### Uninstalling

```bash
/opt/openscanner-ai/app/scripts/uninstall.sh           # keeps settings and models
/opt/openscanner-ai/app/scripts/uninstall.sh --purge   # removes everything
```

Ollama and its model cache are left in place either way, since other apps may use them.

## Connecting to OpenScanner

1. In the OpenScanner UI, go to **Settings → Transcription** and enable **AI Transcription**.
2. Set the **Backend** to **Remote**.
3. Enter the server URL (for example `http://192.168.1.100:8090`) and click **Test**.
4. Pick a **Model** from the list, which is queried live from this server.

## Installer reference

Pass options after `bash -s --`:

```bash
curl -fsSL https://github.com/briannippert/OpenScanner.AIServer/releases/latest/download/install.sh \
  | bash -s -- --port 8099 --llm-model gemma4:e4b --yes
```

Options that take a value accept either `--port 8099` or `--port=8099`.

| Option | Effect |
|---|---|
| `--version TAG` | Install a specific release, for example `v0.1.42`. The default is the latest. |
| `--tarball PATH` | Install from a local release tarball instead of downloading one. |
| `--migrate-from DIR` | Carry settings and models over from a git-clone install at `DIR`. Normally detected automatically. |
| `--port N` | Set the listening port and skip the prompt. |
| `--whisper-model NAME` | Set the default transcription model and skip the prompt: a Whisper model such as `large-v3-turbo-q5_0` (the default), or a Parakeet model such as `parakeet-tdt-0.6b-v2-q8_0`. |
| `--llm-model NAME` | Select the Ollama model and skip the prompt. `--ollama-model` is an alias. |
| `--ollama-url URL` | Override the Ollama origin. Otherwise `Address:OllamaUrl` is used. |
| `--upgrade-ollama` | Force an upgrade of the managed local Ollama using the official installer. |
| `--skip-ollama` | Leave Ollama and the `Address` settings untouched. Cannot be combined with the model, URL, or upgrade options. |
| `--cpu-only` | Do not build or use GPU acceleration, even if an NVIDIA GPU is present. |
| `--rebuild-whisper` | Rebuild `whisper-server` and `parakeet-server` on this machine, for example after changing the CUDA toolkit. |
| `--no-model` | Do not download or check the transcription model. |
| `--user NAME` | Account the service runs as. The default is the user running the installer. |
| `--yes` | Never prompt. Keeps the current settings, or uses the defaults on a first install. |
| `--help` | Show all options. |

Prompts are also skipped when there is no terminal to ask on, such as in a provisioning script.

### What gets installed where

Everything lives under `/opt/openscanner-ai` (set `OPENSCANNER_AI_HOME` to use another location):

| Path | Contents | On update |
|---|---|---|
| `app/` | The release: the self-contained server, the prebuilt `whisper-server` and `parakeet-server`, and the install scripts | Replaced |
| `app.prev/` | The previous release, kept for rollback | Replaced |
| `bin/` | `update_on_start.sh`, which the service runs at startup to apply an update from the web UI | Replaced by the installer |
| `config/appsettings.json` | Your settings, layered over the release's defaults | Kept |
| `whisper/models/` | Downloaded Whisper and Parakeet models | Kept |
| `data/gazetteer/` | Downloaded street and business lists, one file per city | Kept, refreshed monthly |
| `whisper/bin/` | A `whisper-server` and `parakeet-server` compiled on this machine, when one was needed | Kept, rebuilt when the release moves to a newer whisper.cpp or the build has no `parakeet-server` |

### Whisper and the GPU

Each release ships a portable CPU build of `whisper-server`. A CUDA build has to match the CUDA version on the machine, so it is not shipped: when the installer finds a working NVIDIA GPU, it installs the CUDA toolkit and build tools if they are missing and compiles `whisper-server` there. This takes several minutes on the first install and is reused by later updates.

- If the CUDA build fails, the installer falls back to CPU transcription and says so. Rerun with `--rebuild-whisper` once the toolkit is fixed.
- On a CPU without the instructions the prebuilt binary needs (AVX2 on x86-64), the installer compiles a CPU build for the machine.
- This project does not install or update NVIDIA drivers.
- AMD and Intel GPUs work with a `whisper-server` built with Vulkan (`-DGGML_VULKAN=ON`), which the installer does not do. OpenScanner's Steam Deck setup (`scripts/steamdeck/setup.sh` in the OpenScanner repo) builds one and runs this server with it.

### LLM model selection

The prompt offers `gemma4:e4b`, `qwen3:4b` (smaller), or a custom model; pressing Enter keeps the configured `Address:Model`. A model is downloaded only if it is missing. The installer then test-loads it with the same settings the API uses (8,192-token context, thinking disabled, JSON Schema output) and unloads it afterwards. Model and URL settings are saved only after this verification succeeds.

### Local Ollama

When `Address:OllamaUrl` is a local HTTP loopback address with an explicit port (1024–65535), the installer manages Ollama for you:

- Installs Ollama if its CLI or service is missing, then starts and enables `ollama.service`.
- Writes `/etc/systemd/system/ollama.service.d/openscanner.conf`, which binds Ollama to loopback and sets `OLLAMA_NUM_PARALLEL=1` and `OLLAMA_MAX_LOADED_MODELS=1`. Other drop-ins are preserved.
- Keeps the installed Ollama version unless you pass `--upgrade-ollama` or a model download reports that a newer version is required. In that case the official [Linux installer](https://docs.ollama.com/linux) runs once and setup retries.

### Remote Ollama

For a remote URL or an HTTPS reverse proxy, the installer only downloads the model and runs the API verification against that endpoint. It does not change that host's installation or service, and upgrades must be done there. URLs must be HTTP(S) origins without credentials, paths, query strings, or fragments.

### If a step fails

Preparation happens while the existing service keeps running: downloading the release, setting up Ollama, building `whisper-server`, and fetching models. A failure there leaves the running install untouched.

The service is stopped only for the final switch. If the new release does not stay up, the previous release, its settings, and its systemd unit are restored and restarted. Packages, Ollama, and models that were already installed are not rolled back.

## Manual setup

To run from source instead of a release, you need the .NET 10 SDK, whisper.cpp, and Ollama. Build whisper.cpp:

```bash
git clone https://github.com/ggerganov/whisper.cpp.git
cd whisper.cpp

cmake -B build                  # CPU-only
# cmake -B build -DGGML_CUDA=ON # or with CUDA
cmake --build build --config Release   # produces build/bin/whisper-server

bash models/download-ggml-model.sh large-v3-turbo-q5_0
```

For the LLM, install and start [Ollama](https://ollama.com/) and pull the model:

```bash
ollama pull gemma4:e4b
```

Keep Ollama bound to loopback, and set `OLLAMA_NUM_PARALLEL=1` and `OLLAMA_MAX_LOADED_MODELS=1` in its service environment.

Then point `appsettings.json` at your paths (see [Configuration](#configuration)) and run the server:

```bash
dotnet run --urls "http://0.0.0.0:8090"
```

Without `--urls`, the development default is port 5000.

## Configuration

The easiest way to change settings after install is the [settings web UI](#settings-web-ui). To edit by hand, put your settings in `/opt/openscanner-ai/config/appsettings.json`; changes are picked up without a restart. The file only needs the values you want to change; everything else comes from the release's defaults, and the installer writes the Whisper and LLM values there for you. For example:

```json
{
  "Geocoding": { "DefaultCity": "Derry", "DefaultState": "NH" }
}
```

When running from source, edit `appsettings.json` in the checkout, or put overrides in `appsettings.Local.json` (git-ignored; the web UI writes there). Either way, any setting can also be overridden with an environment variable that uses double underscores, for example `Address__Model=qwen3:1.7b` or `Geocoding__TimeoutSeconds=60`.

### `Whisper`

| Key | Default | Purpose |
|---|---|---|
| `ModelsDir` | — | Directory of `ggml-*.bin` models. Also drives `/models`. |
| `WhisperServerBinary` | — | Path to the built `whisper-server` binary. |
| `ParakeetServerBinary` | `parakeet-server` beside `whisper-server` | Path to the built `parakeet-server` binary, which runs `parakeet-*` models. |
| `DefaultModel` | `large-v3-turbo-q5_0` | Model pre-warmed at startup and used when a request omits `model`. Whisper or Parakeet. |
| `BasePort` | `8100` | First loopback port for spawned `whisper-server` processes. |
| `InstancesPerModel` | `1` | Processes per model, which sets the concurrency for a single model. |
| `MaxResidentModels` | `1` | Distinct models kept in memory. Loading another model first evicts the least recently used one and waits for it to exit, so switching models needs memory for only one at a time. A model with requests in flight is evicted after they finish. |
| `Threads` | `0` | Threads per process (`0` = all cores). |
| `UseGpu` | `true` | Set to `false` to disable the GPU. |
| `StartupTimeoutSeconds` | `120` | How long to wait for a model to load. |
| `TimeoutSeconds` | `120` | Per-inference request timeout. |
| `DefaultPrompt` | radio prompt | Decoding bias used when a request omits `prompt`. Whisper only; Parakeet takes no prompt. |

Ports `BasePort` … `BasePort + InstancesPerModel × MaxResidentModels` are used internally and bound only to `127.0.0.1`. Only the .NET server's own port is exposed on the network.

If a `whisper-server` process exits unexpectedly, the next request for that model replaces it automatically. A model load that is in progress continues even if the requesting client disconnects. When `DefaultModel`, `UseGpu`, `Threads`, `InstancesPerModel` or `MaxResidentModels` change, loaded models are restarted with the new values once their in-flight requests finish.

## Settings web UI

Open the server's address in a browser (for example `http://192.168.1.100:8090/`, which redirects to `/admin/`). It uses OpenScanner's design and has these pages:

| Tab | What it does |
|---|---|
| **Status** | Transcription readiness and loaded models, CPU/GPU and live VRAM use, Ollama reachability and loaded models, street lists |
| **Queue** | What is running and waiting right now for transcription and for the LLM, refreshed every second, and how long each of the last 100 requests waited and ran. A request marked *gave up waiting* reached its time limit before its turn, so the model is getting more work than it can do. Shows no transcript text |
| **Transcription**, **LLM**, **Location** | Edit settings, including the known-places list. Changes are validated, written to `config/appsettings.json` (the previous file is kept as `appsettings.json.prev`), and take effect without a restart |
| **Location → Street lists** | **Refresh from OpenScanner** reads the towns your OpenScanner channels cover (set **OpenScanner URL** first) and downloads each one's street and business list, retrying when OpenStreetMap's server is busy. These towns are loaded at every start. For a channel covering many towns, add a **Region**: its name is the channel's city in OpenScanner (such as `Seacoast`), and it covers the towns you list or, without a list, those of the state within some miles of a center town, less any you exclude. A call there is located in the town it names, or the only one that has its street |
| **Models** | Download Whisper and Parakeet models from a fixed catalog, delete unused ones, and pull Ollama models, with progress |
| **Test** | Upload a clip and transcribe it with one or two models side by side, with timings |
| **Logs** | The server's recent log entries (the last 2,000), with level and text filters |
| **Software Update** | The running version, and one-click updates to the latest release (see [Updating](#updating)) |

There is no login: like the rest of the API, the UI trusts your network, so don't expose the port to the internet. To limit what a visitor could do, the UI cannot change binary paths, the models directory or the port (re-run the installer for those), it can only download models from its built-in catalog, and its API refuses requests from other websites. A setting overridden by an environment variable is shown as locked.

## Parakeet models

Besides Whisper, the server runs NVIDIA's Parakeet TDT 0.6B models through whisper.cpp's Parakeet support, using `parakeet-server` (in [`native/parakeet-server`](native/parakeet-server), built by `scripts/build_whisper.sh` alongside `whisper-server`). Any model whose id starts with `parakeet-` runs in `parakeet-server`; it is listed by `/models` with `"engine": "parakeet"` and requested like any other model.

The default is Whisper `large-v3-turbo-q5_0`, which hears scanner audio most accurately. Parakeet is the faster choice, especially without a GPU.

The recommended Parakeet model is the English-only [Parakeet TDT 0.6B v2](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2) (CC-BY-4.0, by NVIDIA). No ggml file of it is published, so [`scripts/convert_parakeet.sh`](scripts/convert_parakeet.sh) builds one on the machine: it downloads NVIDIA's checkpoint (2.5 GB) and CPU-only PyTorch (~1 GB) into a temporary directory, converts with whisper.cpp's converter, quantizes to q8_0 (629 MB), and deletes the rest. It takes about a minute and needs `python3-venv`. The installer runs it when v2 is chosen, and the web UI's **Models** tab offers it as **Build**. The multilingual v3 downloads ready-made from [ggml-org/parakeet-GGUF](https://huggingface.co/ggml-org/parakeet-GGUF).

On 30 Salem Fire and Police calls on a GTX 1070:

| | `parakeet-tdt-0.6b-v2-q8_0` | `parakeet-tdt-0.6b-v3-q8_0` | `large-v3-turbo-q5_0` |
|---|---|---|---|
| Addresses heard correctly (of 21) | 20 | 18 | 21 |
| Mean time per call (GPU) | 315 ms | 290 ms | 854 ms |
| VRAM per instance | ~960 MB | ~890 MB | ~950 MB |

- **v2 keeps transmission openings** (the unit and address) that the multilingual v3 often drops. v3 appears to mistake noisy radio for another language.
- **v2 writes most numbers as digits.** v3 writes them as words ("eleven Tyler Street").
- **Neither adds text that wasn't said,** which Whisper does on squelch and background noise ("*phone rings*").
- **Parakeet ignores the prompt**, so channel vocabulary does not help it. Whisper turbo still catches a few short call signs v2 misses ("Channel 117").

Compare models on your own audio in the web UI's **Test** tab; switching the default there takes effect without a restart.

## Transcript correction

Speech models mishear radio vocabulary as similar-sounding words: "Film 221" for "Salem 221", "Tension Engine 1" for "Attention Engine 1", "Matic 1" for "Medic 1". After transcription, `/transcribe` fixes these in three steps:

1. **Spoken times.** Dispatch ends most fire transmissions with the 24-hour time, and the speech model writes "ten forty-four" as `10-44`, `1044` or `10:44`. At 10 o'clock, `10-44` is also how a ten-code is written. A number is rewritten as `H:MM` only when it is within 5 minutes before or 2 minutes after the local time of the recording, and it is either the last thing said or comes right after "time" or "timeout". A three-digit number (`223`, often a unit) needs the keyword. The same number repeated at the end of an earlier clause in the readback is rewritten too. Real ten-codes are left alone: one can only match the clock during 10:xx or 22:xx, and then only in that 7-minute window. On 186,000 stored transcripts from seven Salem-area channels, the times said after "time"/"timeout" fell between 3 minutes before and 1 minute after the recording, and no channel used 12-hour times. The rule rewrote 7,665 of 49,758 Salem Fire calls and 425 of 130,140 Salem Police calls (mostly mileage-and-time transport reports); none we sampled was wrong.
2. **Known fixes**, a list you keep on the web UI's **Transcription** tab ("File One" → "Fire Alarm"), applied by whole-word match, ignoring case. Instant and predictable; use it for anything the model misses.
3. **The LLM** (the metadata model, `Address:Model`), given the transcript, the radio vocabulary, your known fixes, and the town's street list. It is asked for a list of `from` → `to` corrections, never a rewritten transcript, and the server applies each one only if:
   - `from` appears in the transcript exactly;
   - no number changes, whether written as digits or words;
   - the replacement sounds like the original;
   - it is more than a grammar or spelling change;
   - any street it names is in the street list;
   - it does not replace words that are already correct radio vocabulary ("Charlie Level", "Medic 1").

   A reply proposing more than 8 changes is ignored.

The response's `text` is the corrected transcript; `rawText` and `corrections` show what the speech model heard and what changed. If the LLM fails or times out, the transcript comes back with only the known fixes applied, and `correctionError` says why. Send `correct=false` to skip correction for one request, or turn it off with `Correction:Enabled`.

On the same 30 Salem calls with Parakeet v2, the LLM made 16 corrections on 11 calls: unit names ("Salem 221", "Medic 1", "Attention Engine 1"), radio terms ("Interior is reporting", "Charlie response", "Mile Marker") and street spellings ("Oakridge Avenue"). None of its corrections we found was wrong. It did not change any address, since v2 already heard 20 of 21. It adds about 0.6 s per call: the median was 0.88 s per call, including transcription, on a GTX 1070 shared with the LLM. The first call after the model loads takes a few seconds longer while Ollama caches the street list.

| Key | Default | Purpose |
|---|---|---|
| `Correction:Enabled` | `true` | Correct transcripts by default. |
| `Correction:KnownFixes` | `[]` | `[{"From": "File One", "To": "Fire Alarm"}]`; whole-word, case-insensitive. |
| `Correction:TimeoutSeconds` | `60` | Bounds the LLM call, including waiting behind other LLM calls. Keep it well under the time the client waits for `/transcribe` (120 s in OpenScanner), which also covers the transcription. |
| `Correction:TimeZone` | server's | IANA zone of the radio system (`America/New_York`), for matching spoken times. |

### `Address` (LLM)

| Key | Default | Purpose |
|---|---|---|
| `OllamaUrl` | `http://127.0.0.1:11434/` | Ollama origin. |
| `Model` | `gemma4:e4b` | Model used for metadata, address extraction, and candidate selection. |
| `TimeoutSeconds` | `120` | Bounds each model call once it starts. |
| `QueueTimeoutSeconds` | `300` | Bounds the wait behind earlier calls, so a burst of transmissions does not time out while queued. |
| `ContextWindowTokens` | `8192` | Context window of every model call (4,096–32,768), sized for [`/v2/transmission`](#post-v2transmission), which sends call history as well as the transcript. One size for all, as Ollama reloads the model when it changes. Larger windows use more VRAM. |
| `MaxHistoryCalls` | `10` | The most history calls a [`/v2/transmission`](#post-v2transmission) request may carry (1–50). More help link follow-ups but make each answer slower. OpenScanner reads this from `/health` and sends no more. |
| `MaxHistoryCharacters` | `6000` | The most text those calls may carry in all (1,000–40,000). About 4 characters are a token, so raise `ContextWindowTokens` with it. |
| `ContextModel` | `Model` | Ollama model for `/v2/transmission` extraction only. Its location fallback and every other call keep `Model`. |
| `ContextThink` | `false` | Turns on model thinking for `/v2/transmission` extraction. It is much slower: a few hundred to over 1,000 extra tokens per call. Raise `TimeoutSeconds` with it. On a busy channel it can keep the model busy all the time, which delays analysis and summaries; transcripts are not delayed, because corrections go first. |
| `ThinkTokens` | `2048` | Output budget for thinking, on top of the JSON answer's (256–8,192). A call that runs out of budget fails with 502. |
| `ReservedVramMb` | `4000` | Installer-only estimate of LLM VRAM, subtracted before sizing the Whisper pool. See [GPU memory](#gpu-memory-sharing-a-card-between-whisper-and-the-llm). |

Model calls run one at a time, transcript corrections first (a transcript isn't returned until it is corrected, and a correction takes under a second), then in arrival order, with a context of `ContextWindowTokens`, a 512-token output limit, and model thinking disabled. Output is constrained by a JSON Schema and validated again by the server. The model stays warm for five minutes after use.

### `Geocoding`

| Key | Default | Purpose |
|---|---|---|
| `Endpoint` | US Census one-line address endpoint | Census-compatible geocoder. |
| `Benchmark` | `Public_AR_Current` | Census dataset. |
| `TimeoutSeconds` | `30` | Total queue and request timeout for a provider lookup. |
| `DefaultCity` / `DefaultState` | `Salem` / `NH` | Locality added to lookups when a transmission does not state one. |
| `MaxMiles` | `25` | Locations farther than this from the channel's town, region or county get no pin. See [Implausible locations](#implausible-locations). |
| `PlaceEndpoint` | `https://photon.komoot.io/api/` | Photon instance for business and landmark lookups. |
| `StreetEndpoint` | `https://photon.komoot.io/api/` | Photon instance for street and building fallbacks. |
| `Places` | one example entry | Local directory of known businesses and radio aliases. See [Business names](#business-names). |
| `Gazetteer:Enabled` | `true` | Download and use each city's street and business list. See [The city gazetteer](#the-city-gazetteer). |
| `Gazetteer:Endpoint` | `https://overpass-api.de/api/interpreter` | Overpass API instance the lists are downloaded from. |
| `Gazetteer:RefreshDays` | `30` | Age after which a city's list is downloaded again. |
| `Gazetteer:CacheDir` | `data/gazetteer` under the install root | Where the lists are kept. |
| `Gazetteer:TimeoutSeconds` | `180` | Time allowed for one city's download. |

## API

| Endpoint | Purpose |
|---|---|
| [`GET /health`](#get-health) | Server status, loaded models, and hardware |
| [`GET /models`](#get-models) | Installed Whisper and Parakeet models |
| [`POST /transcribe`](#post-transcribe) | Transcribe a WAV file, optionally with incident metadata |
| [`POST /transmission`](#post-transmission) | Extract incident metadata and location from a transcript |
| [`POST /v2/transmission`](#post-v2transmission) | The same for the newest call, using earlier calls and radio IDs as context |
| [`POST /v2/incident/summary`](#post-v2incidentsummary) | One headline, summary and timeline for all transmissions of an incident |
| [`POST /v2/unit-status`](#post-v2unit-status) | What fire and EMS transmissions say about each unit, read by rule |
| [`POST /address`](#post-address) | Extract and geocode a location from a transcript |
| [`POST /geocode`](#post-geocode) | Standalone US street-address lookup |

Interactive documentation is at `/swagger` (for example `http://localhost:8090/swagger`), and the OpenAPI document is at `/swagger/v1/swagger.json`. Both are enabled in development and production.

Errors return an `{"error": ...}` body with these status codes:

| Status | Meaning |
|---|---|
| 400 | Invalid request, or an unknown or uninstalled `model` |
| 502 | `whisper-server` failed, or the model or provider returned malformed output |
| 503 | A backend (Whisper, Ollama, or a geocoding provider) is unavailable or not configured |
| 504 | Inference, queue, or geocoding timeout |

The LLM endpoints work independently of Whisper readiness.

### GET /health

```json
{
  "status": "ok",
  "version": "0.1.42+abc1234def",
  "defaultModel": "large-v3-turbo-q5_0",
  "binaryFound": true,
  "parakeetBinaryFound": true,
  "defaultModelFound": true,
  "loadedModels": ["large-v3-turbo-q5_0"],
  "acceleration": "GPU (CUDA)",
  "cpu": "Intel Core i7-12700K",
  "gpu": "NVIDIA GeForce RTX 3080",
  "gpuMemoryMb": 10240,
  "gazetteer": [
    { "city": "Salem", "state": "NH", "streets": 651, "places": 461, "fetchedAt": "2026-11-14T14:26:59Z" }
  ]
}
```

`acceleration` is `GPU (CUDA)` when `nvidia-smi` finds a GPU, `GPU (Vulkan)` when `vulkaninfo` finds a hardware Vulkan device and `Whisper:UseGpu` is on, and `CPU` otherwise. Vulkan is reported only as available: `whisper-server` uses it only if it was built with Vulkan. `gpuMemoryMb` is reported for NVIDIA GPUs only.

`gazetteer` lists the cities whose street and business lists are loaded.

### GET /models

Lists the models installed in `ModelsDir` whose server binary is present. OpenScanner queries this to populate its remote-model dropdown. `engine` is `whisper` or `parakeet`.

```json
{ "models": [
  { "id": "large-v3-turbo-q5_0", "label": "large-v3-turbo-q5_0", "engine": "whisper" },
  { "id": "parakeet-tdt-0.6b-v3-q8_0", "label": "parakeet-tdt-0.6b-v3-q8_0", "engine": "parakeet" }
] }
```

### POST /transcribe

Transcribes an audio file sent as multipart form data. OpenScanner sends a pre-filtered 16 kHz mono WAV.

```bash
curl -X POST http://localhost:8090/transcribe \
  -F "file=@recording.wav" \
  -F "model=small.en" \
  -F "prompt=Dispatch, Unit 1, 10-4, copy, over."
```

| Field | Required | Purpose |
|---|---|---|
| `file` | yes | WAV audio file |
| `model` | no | Model id from `/models`. Defaults to `DefaultModel`. |
| `prompt` | no | Context prompt to guide accuracy. Defaults to `DefaultPrompt`. Whisper only; Parakeet models ignore it. |
| `includeMetadata` | no | `true` to also return incident metadata |
| `correct` | no | `false` to skip [transcript correction](#transcript-correction) for this request. Defaults to `Correction:Enabled`. |
| `recordedAt` | no | ISO 8601 time the audio was recorded, such as `2026-12-16T15:44:24Z` (no offset means UTC). Spoken times are checked against it. Defaults to now, which is right for live audio; send it when transcribing older recordings. |
| `service` | no | `police` or `fire` context for metadata. Does not change the audio decoding prompt. |
| `defaultCity`, `defaultState` | no | Locality for this lookup. See [Default locality](#default-locality). |

The response is the transcript. `{"text": ""}` means the audio was blank or silent. With [transcript correction](#transcript-correction) on (the default), `text` is the corrected transcript, and the response adds `rawText`, `corrections` and, if the LLM failed, `correctionError`:

```json
{
  "text": "Salem 221, go ahead. 71 Melville Circle.",
  "rawText": "Film 221, go ahead. 71 Melville Circle.",
  "corrections": [{ "from": "Film 221", "to": "Salem 221", "source": "model" }]
}
```

`source` is `time` for a spoken time written as `H:MM`, `list` for a known fix and `model` for an LLM correction. With `correct=false` or correction turned off, the response is only `{"text": "..."}`.

With `includeMetadata=true`, the response adds `metadata` and `metadataError`:

```bash
curl http://localhost:8090/transcribe \
  -F 'file=@dispatch.wav' \
  -F 'includeMetadata=true' \
  -F 'service=fire' \
  -F 'defaultCity=Salem' \
  -F 'defaultState=NH'
```

```json
{
  "text": "Engine 2 dispatched for a structure fire.",
  "metadata": {
    "callType": "fire",
    "service": "fire",
    "summary": "Engine 2 dispatched for a structure fire.",
    "incidentStatus": "dispatched",
    "location": {
      "address": null, "houseNumber": null, "street": null, "unit": null,
      "city": null, "state": null, "postalCode": null, "country": null,
      "crossStreet": null, "placeName": null, "geocode": null
    }
  },
  "metadataError": null
}
```

`metadata` is the same object that `/transmission` returns, or `{}` for routine chatter or silence. If extraction fails, or the transcript exceeds 2,000 characters, the endpoint still returns HTTP 200 with the full transcript, `metadata: null`, and the reason in `metadataError`. Audio and transcription failures return the usual error statuses. Metadata adds LLM and geocoding latency to the request.

### POST /transmission

Parses one transmission into incident metadata and a location.

```bash
curl http://localhost:8090/transmission \
  -H 'Content-Type: application/json' \
  -d '{"text":"207, Ill stop. 207. 42, Kelly Road, Mass, 3, Victor, Yankee Yankee, 6-2. Copy.","service":"police","defaultCity":"Salem","defaultState":"NH"}'
```

| Field | Required | Purpose |
|---|---|---|
| `text` | yes | Transcript. Nonblank, at most 2,000 characters. |
| `service` | no | `police` or `fire`, case insensitive. The source channel. |
| `defaultCity`, `defaultState` | no | Locality for this lookup. See [Default locality](#default-locality). |

Example response (coordinates omitted):

```json
{
  "callType": "traffic_stop",
  "service": "police",
  "summary": "Traffic stop at 42 Kelly Road.",
  "incidentStatus": null,
  "location": {
    "address": "42 Kelly Road",
    "houseNumber": "42",
    "street": "Kelly Road",
    "unit": null,
    "city": null,
    "state": null,
    "postalCode": null,
    "country": null,
    "crossStreet": null,
    "placeName": null,
    "geocode": null
  }
}
```

Response behavior:

- Routine chatter such as "copy", "I'm out", and "roger" returns HTTP 200 with `{}`, and no geocoder is called.
- A small model sometimes answers chatter with one of its prompt examples ("Traffic stop at Taco Bell, ..."). A summary that repeats an example's business, street or plate that the transmission does not contain is treated as chatter.
- `placeName` is cleared when it is a radio unit ("Rescue 2") or only an incident description ("Chest pain").
- Missing fields are null. A substantive call can have metadata without a location, such as a medical complaint.
- The model classifies the first incident mentioned. Classifications and summaries are model interpretations.
- `incidentStatus` is `dispatched`, `en_route`, `on_scene`, `cleared`, or null, based on explicit statements.
- `location` has the same shape as the [`/address`](#post-address) response. A geocoding failure keeps the metadata and returns `location.geocode: null`.

Machine-readable JSON Schemas are in [schemas/transmission-request.schema.json](schemas/transmission-request.schema.json) and [schemas/transmission-response.schema.json](schemas/transmission-response.schema.json).

#### Call types and channels

A supplied `service` is the source channel and is authoritative: it sets the returned `service` and limits which call types can be returned. Without it, the model infers the service only when it is clear, and the inferred service's allowlist still applies.

| Channel | Allowed call types |
|---|---|
| Police | `traffic_stop`, `traffic_collision`, `security_alarm`, `assault`, `domestic_disturbance`, `theft`, `burglary`, `suspicious_activity`, `welfare_check`, `disturbance`, `hazard`, `public_assistance`, `other` |
| Fire | `traffic_collision`, `fire`, `medical`, `rescue`, `alarm`, `hazard`, `public_assistance`, `other` |

- `other` is substantive incident information of an unknown type, or a type that is not available on its channel. The summary and location are preserved.
- `security_alarm` is a police security, burglar, or residential motion alarm, not a confirmed burglary. `alarm` is reserved for fire-service alarms.
- The server enforces these allowlists even if the model violates its output schema. A model response of `alarm` on police maps to `security_alarm`, `welfare_check` on fire maps to `public_assistance`, and any other invalid combination maps to `other`.
- These restrictions implement the application's channel taxonomy. They are not a claim about which agencies respond in reality.

Classification rules worth knowing:

- **"Fire alarm" as a dispatch identifier.** "Fire alarm" is normally the fire dispatcher's radio name, so it is rewritten to "Dispatch" before classification unless the words around it describe an actual alarm ("fire alarm activation", "a residential fire alarm", "trouble with her fire alarm"). "Still alarm" and "box alarm" are response levels, used for medical calls too, and are rewritten to "assignment"; a "radio box alarm" is a real alarm and is kept.
- **Alarm and fire need support.** A call is returned as `alarm` or `fire` only when its own words support it (an activation, detector, panel or reset; smoke, flames or a described fire) or it continues an earlier call of that type. Otherwise it takes the linked call's type, or `other`. A department's name ("Rye Fire") is not support. A transmission of nothing but "fire" or "fire alarm", including the speech model repeating "Fire. Fire. Fire." on noise, is routine chatter and is not sent to the model.
- **Hails and hospital runs.** A call that only raises or acknowledges a unit ("Rescue 1, Fire Alarm. Go ahead.") is routine chatter and is not sent to the model. On a fire channel a hospital run (transporting a patient, off at a hospital, the trip's mileage, a patient refusal) is `medical`, even when the model takes it for chatter; its summary is then the transmission itself.
- **Police shorthand traffic stops.** A terse business or location followed by a registration state and plate is a traffic stop even without the word "stop", unless an explicit alarm, theft, or other incident is stated. Radio unit IDs and "in the area" do not establish a stop.
- **Notifications.** A crash or accident notification is a substantive `other` update. Its stated address is the notification destination, not automatically a crash scene. A location plus an MDT-message update with no stated incident type is also `other`.

#### Using the results in OpenScanner

For a map, use `location.geocode.latitude` and `longitude`, then filter on `callType` and `service`. Coordinates may rely on the default locality when the transmission omits one, and `precision: "street"` pins should be labeled as approximate.

This endpoint does not create incident IDs, persist events, or link successive transmissions. OpenScanner should attach the feed ID and received UTC timestamp and group related transmissions into incidents itself; an update alone may not identify its original call type or location. [`/v2/transmission`](#post-v2transmission) fixes that by taking the channel's recent calls as context.

### POST /v2/transmission

Analyzes the newest call on a channel with its recent history and the radio IDs of each speaker. A follow-up such as "Engine 1 on scene" after Engine 1 was dispatched gets a summary that names the incident, the dispatched call's type, and its location. `/transmission` is unchanged, and `/transcribe` metadata still uses it.

```bash
curl http://localhost:8090/v2/transmission \
  -H 'Content-Type: application/json' \
  -d '{
    "service": "fire",
    "transmission": {"text": "Engine 1 on scene, nothing showing.", "timestamp": "2026-11-28T14:05:12Z",
                     "sourceId": 1201, "sourceAlias": "Engine 1", "talkgroupId": 3},
    "history": [
      {"id": "log_123", "text": "Fire alarm to Engine 1, smoke detector activation, 16 Shepherd Ave.",
       "timestamp": "2026-11-28T14:01:02Z", "sourceId": 1, "sourceAlias": "Dispatch", "talkgroupId": 3,
       "callType": "alarm"}
    ]
  }'
```

| Field | Required | Purpose |
|---|---|---|
| `transmission.text` | yes | The call to analyze. Nonblank, at most 2,000 characters. |
| `transmission.timestamp` | no | ISO 8601. Lets the model see how long ago each history call was. |
| `transmission.sourceId`, `sourceAlias` | no | Radio (unit) ID of the speaker and its display name, such as `Engine 1`. |
| `transmission.talkgroupId`, `talkgroupAlias` | no | Talkgroup ID and name. |
| `transmission.speakerChain` | no | Ordered speaker IDs within the call, such as `1201 → 1 → 1201`. |
| `transmission.speakers` | no | The same radios as objects, `{ "id": 1201, "alias": "Car 12", "console": false }`, in key-up order (at most 32). `console` marks a dispatch console; null lets the server decide. Overrides `speakerChain` when sent. |
| `history` | no | Earlier calls, by default up to 10 (see `MaxHistoryCalls`), each with the fields above plus `id`, and optionally the `callType`, `summary`, `incidentStatus` and `address` an earlier analysis returned and the client's own `incidentId`. Combined text at most 6,000 characters by default (`MaxHistoryCharacters`). `/health` reports both limits as `maxHistoryCalls` and `maxHistoryCharacters`. |
| `service`, `defaultCity`, `defaultState` | no | As for [`/transmission`](#post-transmission). |

Alias, ID and `callType` strings are at most 100 characters and `summary` at most 500, without control characters. A history timestamp may not be later than `transmission.timestamp`. History is ordered by timestamp when every call has one, and otherwise read oldest first as sent.

The response is the `/transmission` response with two more fields, and sometimes a third (`earlierCallIds`):

```json
{
  "callType": "alarm",
  "service": "fire",
  "summary": "Engine 1 on scene at the smoke detector activation at 16 Shepherd Ave; nothing showing.",
  "incidentStatus": "on_scene",
  "location": { "address": "16 Shepherd Ave", "houseNumber": "16", "street": "Shepherd Ave", "...": "..." },
  "relatedCallId": "log_123",
  "locationSource": "history"
}
```

- `relatedCallId` is the `id` of the history call this one continues, or null. Linking requires evidence such as the dispatched unit replying, the same field radio, the same address (within 15 minutes, a house number on a street that sounds the same decides, as with "73 East Haverhill Street" and "73 East Averill Street"), or, within three minutes of a call that gives no place of its own, the same uncommon words ("blood pressure"); sharing a channel is not enough.
- `earlierCallIds`, when present, lists history calls of the last three minutes that this call explains: they had no address and no incident with other calls, and share uncommon words with this one, which says where ("EMD pending for Madeline Court", then the dispatch to 4 Madeline Court). Put them in this call's incident.
- On a police channel an officer's number ("3-6-3, ...") links a call to that officer's newest incident call of the last ten minutes, unless the officer cleared since or the two calls have different types or places.
- A call typed `other` that has no place and no link, and says only names, numbers and unit status, or reads out a license on a police channel, is routine chatter (`{}`).
- **Field radios.** On a repeated or trunked channel `sourceId` is usually the dispatch console that keyed last; the unit is in `speakerChain`/`speakers`. The server treats a radio as a console when it is flagged or aliased as one (`Dispatch`, `Fire Alarm`, ...), or heard with several different radios across the request. A radio is confirmed as a unit when the client flags it `console: false`, aliases it as anything other than a console, or it is heard in at most a third of a history of four or more calls.
  - A confirmed radio heard in both calls supports the model's link. When both calls have field radios and none is shared, the link needs a unit, location or plate named in both texts; a number heard in most of the history or a road number (`Route 28`) is not evidence. Nor are the names of the channel's towns, state and talkgroups, or words like `Road`.
  - A call that gives its own address, with a house number and a street both clearly different from the earlier call's, is never linked to it, whoever is speaking. If only one of them differs it is taken as one address heard two ways (`12 Oakdell Road`, `12 Oakdale Road`). Hospital runs and corrected addresses are exempt.
  - When the model links nothing, the server links the newest analyzed history call (one with a `callType`) in which a confirmed radio of this call was heard, unless that radio cleared since (`clear`, `available`, `in service`, `returning`), the call is a new dispatch (`caller`, `in the area of`, `traffic stop`, ...), names a location the earlier call did not, states a different call type, or is more than 60 minutes later.
- **Radio IDs never appear in summaries.** The model is given radio names only; IDs are used by the server for linking. A radio with no alias is simply not named, so add aliases to see who is speaking. IDs in the history summaries a client sends back, and any the model writes anyway, are removed ("Radio 864017 requests a tow." becomes "Unit requests a tow.").
- `locationSource` is `transmission` when the location was spoken in this call, `history` when it was taken from the related call, and null when there is no location. A location spoken in the current call always wins.
- When a call is linked but the model returns no location, the server extracts the location from the related call's own text, at the cost of one more short model call. When the model can only call a linked follow-up `other`, it takes the related call's stored `callType` if that type is allowed on the channel.
- An inherited location is accepted only when its house number, street, cross street and business name all appear in the related call's text, and it is geocoded against that text. A location the model copied from an unrelated call, or invented, is dropped.
- Routine chatter still returns `{}`, even when history holds an incident. A status update on a related call (en route, on scene, cleared) is substantive.
- Only the current call is described. History is context and never produces its own result.

JSON Schemas: [schemas/transmission-v2-request.schema.json](schemas/transmission-v2-request.schema.json) and [schemas/transmission-v2-response.schema.json](schemas/transmission-v2-response.schema.json).

#### Calling v2 from OpenScanner

- **Detecting it.** Look for `/v2/transmission` under `paths` in `/swagger/v1/swagger.json`, as for `/transmission`, and fall back to v1 on older servers.
- **The current call.** Send `CallLog.Transcription`, `Timestamp`, `SourceID`, `TargetID` (as `talkgroupId`) and `SpeakerChain`. Take `sourceAlias` and `talkgroupAlias` from the channel's SRC and TG aliases. Also send `speakers`: each ID of `SpeakerChain` (or `SourceID` alone) with its SRC alias and `console: true` for the channel's dispatch consoles, so units are confirmed even on a quiet channel.
- **History.** Send up to 10 earlier transcribed calls from the same channel (alpha tag and frequency), with their aliases, speakers, and the `callType` and `summary` already stored for them. Leave out calls with no transcript. Fill the slots first with the newest calls from the last 60 minutes in which a field radio of the current call was heard, then with the newest calls in the incident-grouping window (15 minutes), so a unit's dispatch is not pushed out by other traffic.
- **Grouping.** `relatedCallId` identifies the earlier call directly, so a follow-up can join that call's incident even when it has no coordinates of its own.

### POST /v2/incident/summary

Summarizes all the transmissions of one incident, for example to show in a map popup. The server does not group calls. Send the calls the client grouped, such as a follow-up's `relatedCallId` chain from [`/v2/transmission`](#post-v2transmission).

```bash
curl http://localhost:8090/v2/incident/summary \
  -H 'Content-Type: application/json' \
  -d '{"service": "fire", "calls": [
        {"id": "log_1", "text": "Fire alarm to Engine 1, smoke detector at 16 Shepherd Ave.",
         "timestamp": "2026-11-28T14:01:00Z", "sourceAlias": "Dispatch", "callType": "alarm",
         "incidentStatus": "dispatched", "address": "16 Shepherd Ave"},
        {"id": "log_2", "text": "Engine 1 on scene, nothing showing.", "timestamp": "2026-11-28T14:05:00Z",
         "sourceAlias": "Engine 1", "incidentStatus": "on_scene"}]}'
```

| Field | Required | Purpose |
|---|---|---|
| `calls[].id`, `calls[].text` | yes | 1 to 20 transmissions with unique ids; each text at most 2,000 characters, 8,000 in total. |
| `calls[].timestamp`, `sourceId`, `sourceAlias`, `talkgroupId`, `talkgroupAlias` | no | As for `/v2/transmission`. Calls are ordered by timestamp when every call has one. |
| `calls[].callType`, `summary`, `incidentStatus`, `address` | no | What an earlier `/v2/transmission` call returned for this call. |
| `calls[].matchedAddress` | no | Its `location.geocode.matchedAddress`. The headline and summary use it in place of a misheard street or a list of cross streets. |
| `service` | no | `police` or `fire`. |

The response holds `headline`, `summary` (one to three sentences), `callType`, `status`, `units`, `timeline` (`callId`, `time`, `unit`, `event` for each transmission that added information) and `omitted`. It never says that no units responded or that something was not reported, unless a transmission says there are no units.

What the server enforces rather than trusting the model:

- Every number and name in the headline, summary and timeline must appear in the transmissions, their aliases or their addresses. So must outcome claims such as resolved, safe, stabilized, false alarm, injured, transported, cleared or confirmed. An unsupported summary sentence or timeline entry is dropped, never rewritten. An unsupported headline, or one copied from the model's instructions, is replaced with the call type and first address. `omitted` counts what was dropped.
- When the headline or summary states something no transmission said, the model is told what and asked once more, unless another request is using or waiting for it. If no sentence of the summary survives, the dispatch call's own `summary` is used, then the timeline.
- `callType` is a vote: each call's supplied `callType` counts once, the first call's twice, and the model's pick once and on a tie. An alarm or fire that no transmission describes does not count. A headline that names a different type is replaced.
- Each timeline entry is checked against its own transmission only. A unit is kept only when that call names it or is spoken by it.
- `status` is the latest `incidentStatus` supplied, never the model's guess. `units` are the timeline units and the callers' aliases, without Dispatch.

On 22 incidents (61 calls) built from the reviewed sequence labels, `qwen3:4b` took a median of 4.8 s. `callType` matched the labels for 18 of 22 incidents. On the first attempt, summaries routinely added outcomes no transmission stated ("the incident was resolved with the child safe", "a false alarm", "the patient was stabilized"). Those sentences are now dropped, at about one sentence per incident, so summaries are shorter but stated. Errors that remain come from the transcripts ("Plane 93" for Route 93) or from the model, such as a walk-in medical at the station headlined as a fire alarm. `eval/evaluate_incidents.py` reproduces the measurement from a support package and its sequence labels.

### POST /v2/unit-status

Reads which unit is `dispatched`, `en_route`, `on_scene`, `transporting`, `at_hospital` or `available` from the wording of fire and EMS transmissions. It uses rules, not the model, so it answers at once and can be used on every transmission, including those `/v2/transmission` calls chatter ("Rescue 2, you're available").

```bash
curl http://localhost:8090/v2/unit-status \
  -H 'Content-Type: application/json' \
  -d '{"defaultCity": "Salem", "defaultState": "NH", "towns": ["Windham"],
       "calls": [{"text": "Off at Holy Family, 5.4.", "speaker": "Rescue 1"}]}'
```

`calls` holds 1 to 500 transmissions. The response's `statuses` has one list for each, here `[[{"unit": "Rescue 1", "status": "at_hospital"}]]`.

- `speaker` names the only field radio heard, for transmissions that do not name their unit.
- A null `unit` means every unit on the incident ("all companies available").
- `towns` are other towns whose units may be heard, so "Windham Engine 3" is not taken for the channel's own Engine 3. On a region's channel, only units named with their town are returned.
- Questions, conditions, other people's statuses ("PD on scene") and unclear wording give nothing.

### POST /address

Extracts a location from transcript text and resolves its address and coordinates when possible.

```bash
curl http://localhost:8090/address \
  -H 'Content-Type: application/json' \
  -d '{"text":"Dispatch, respond to 123 Main Street, apartment 4, Springfield."}'
```

| Field | Required | Purpose |
|---|---|---|
| `text` | yes | Transcript. Nonblank, at most 2,000 characters. |
| `defaultCity`, `defaultState` | no | Locality for this lookup. See [Default locality](#default-locality). |

Example response (actual extraction depends on the model):

```json
{
  "address": "123 Main Street, apartment 4, Springfield",
  "houseNumber": "123",
  "street": "Main Street",
  "unit": "4",
  "city": "Springfield",
  "state": null,
  "postalCode": null,
  "country": null,
  "crossStreet": null,
  "placeName": null,
  "geocode": null
}
```

- If several addresses are mentioned, the first is extracted. Partial addresses are supported.
- Intersections use `street` and `crossStreet`. `placeName` holds an extracted business or landmark name.
- Missing fields are null. When no location is found, every field is null and no external lookup is made.
- `geocode` holds the selected provider match, or null when none can be selected. Geocoding outages, invalid responses, timeouts, and ambiguous results never discard the extracted address: the endpoint still returns HTTP 200 with `geocode: null`.
- The extracted fields always stay as transcribed. Corrected or completed spellings appear only inside `geocode`.

The `geocode` object:

| Field | Meaning |
|---|---|
| `matchedAddress` | The provider's canonical address |
| `latitude`, `longitude` | Numeric coordinates from the provider, never from the LLM |
| `provider` | The coordinate source |
| `precision` | `building`, `address`, `place`, `street`, or `intersection` (see below) |
| `attribution` | Attribution to display with OpenStreetMap-derived results ([OpenStreetMap copyright](https://www.openstreetmap.org/copyright)), or the source URL for a local-directory match |

| Precision | Meaning |
|---|---|
| `building` | An OSM building with a matching address. Not a guaranteed rooftop or entrance position. |
| `address` | An address point, or a Census address-range interpolation |
| `place` | A business or landmark lookup |
| `street` | An approximate point on a named street. Never presented as a numbered address. |
| `intersection` | The mapped point where two named streets meet |

[How location lookup works](#how-location-lookup-works) describes how a match is chosen.

### POST /geocode

A standalone street-address lookup against the free [US Census geocoder](https://geocoding.geo.census.gov/geocoder/Geocoding_Services_API.html). It needs no API key or GPU. Unlike the automatic lookup on the other endpoints, it applies no default locality and no fallbacks, so include the city and state or ZIP in the address.

```bash
curl http://localhost:8090/geocode \
  -H 'Content-Type: application/json' \
  -d '{"address":"4600 Silver Hill Rd, Washington, DC 20233"}'
```

| Field | Required | Purpose |
|---|---|---|
| `address` | yes | Nonblank, at most 500 characters. Sent to Census. |
| `context` | no | At most 2,000 characters, such as the original transcript. Used by the local LLM to choose between candidates; never sent to Census. |

Response shape (illustrative coordinates):

```json
{
  "found": true,
  "matches": [
    {
      "matchedAddress": "4600 SILVER HILL RD, WASHINGTON, DC, 20233",
      "latitude": 38.85,
      "longitude": -76.94
    }
  ],
  "provider": "US Census Bureau",
  "selectedMatchIndex": 0,
  "selectionStatus": "single_match",
  "selectedMatch": {
    "matchedAddress": "4600 SILVER HILL RD, WASHINGTON, DC, 20233",
    "latitude": 38.85,
    "longitude": -76.94
  }
}
```

All candidates remain in `matches`. `selectedMatchIndex` is zero-based, and `selectedMatch` is always a provider result.

| `selectionStatus` | Meaning |
|---|---|
| `no_match` | HTTP 200 with `found: false`, `matches: []`, and `selectedMatch: null` |
| `single_match` | The only candidate was selected directly |
| `llm_selected` | The local LLM chose among several candidates using the address and `context` |
| `ambiguous` | Insufficient evidence to choose. Selected index and match are null. |
| `llm_unavailable` | Model failure, timeout, or invalid output. Selected index and match are null. |

Notes:

- A selection is a model suggestion, not a verified location. Candidate lists over 20 entries, or selection prompts over 6,000 characters, stay `ambiguous` to avoid truncation.
- Ranking uses the same model and inference queue as the other LLM endpoints. A ranking failure still returns the successful geocoding response, with `llm_unavailable`.
- Census estimates points along street address ranges; these are not guaranteed rooftop positions. It requires numbered street addresses, so bare intersections, landmarks, and incomplete transcripts may not resolve.

## How location lookup works

`/address`, `/transmission`, and `/transcribe` with metadata all enrich an extracted location the same way. The rules below exist so that a pin is either backed by a provider or absent: the LLM extracts names and selects among candidates, but it never supplies coordinates or address details from memory.

### The city gazetteer

The first time a city and state are used, the server downloads every named street and business inside that city's boundary from OpenStreetMap (one [Overpass API](https://wiki.openstreetmap.org/wiki/Overpass_API) query), saves it under `data/gazetteer/`, and keeps it in memory. The configured default city is downloaded at startup. Salem, NH is 651 streets and 461 businesses in a 250 KB file.

Names from a transmission are then matched against the whole list instead of a ten-result web search:

- **Streets** match on a bounded spelling difference ("Shepherd" for "Shepard"), a word run together or split ("Wood Meadow" for "Woodmeadow"), a missing road type ("Garabedian" for "Garabedian Drive"), or, when spelling finds nothing, the same pronunciation ("Pelum" for "Pelham"). Road type and direction must still agree when they were spoken.
- **Businesses** match on their exact name, or on a close or partial name that the LLM must then confirm against the transmission.
- **Intersections** resolve to the point where the two streets actually meet.

A lookup never waits for a download. Until a city is loaded, and for any city OpenStreetMap has no boundary for, the server uses the live Photon searches described below. A list older than `Gazetteer:RefreshDays` is refreshed in the background, and the old one stays in use if that fails. At most 25 cities are held in memory; the rest stay on disk.

The list only supplies names and map points. A house number is still verified by Census, and an ambiguous name still returns no pin.

### Default locality

When a transmission does not state a city or state, one is added to the lookup query. Precedence is:

1. The city and state extracted from the transmission
2. The request's `defaultCity` and `defaultState`
3. `Geocoding:DefaultCity` and `Geocoding:DefaultState`

Defaults apply only to the lookup. They are never reported as spoken location fields. Blank request values fall back to the server settings; nonblank values are limited to 100 characters with no commas or control characters.

The extraction prompt separates route numbers, radio unit IDs, and registration states from house numbers and incident locality. For example, "28 Taco Bell, California, 677-51-John-4" identifies Taco Bell and a California plate, not a California incident or an address of 28 Taco Bell.

### Implausible locations

A location that is probably wrong gets no pin; the rest of the result is still returned.

- **Plates.** A state followed by plate characters ("New Jersey, Robert, 69, Robert, Sam, Frank") is not the location's state, and "Boston" read out in a plate is not its city. These, names that are not a state, and cities the call does not name are cleared, and the default locality is used. A call that names another state but no town is not looked up.
- **Distance.** A match must be within `Geocoding:MaxMiles` of a street in the default city, which may also be a county or a [region](#the-city-gazetteer). This needs that city's street list; without it there is no distance check.
- **State.** Census answers an address it does not know with a similar one elsewhere ("Palo Alto, NH" gives Palo, Iowa). A match in another state than the one looked up is only accepted for the same town, known to be in range, such as a mutual aid call to Methuen, MA from a New Hampshire channel.

### Numbered street addresses

A numbered address is tried against these sources in order, stopping at the first verified match:

1. **Census.** A provider match may differ from the transcript in two bounded ways, and the house number may never change:
   - *Completing a missing street type.* `16 Garabedian` can resolve to `16 GARABEDIAN DR, SALEM, NH, 03079`. A type that was spoken cannot be replaced, so Street never becomes Drive.
   - *Correcting a misheard name.* `8 Graymoor Woods` can resolve to `8 BRAEMOOR WOODS RD, SALEM, NH`. This allows at most two name edits (fewer for short names) with the same number, name-token count, and directional prefix, and it requires a unique candidate in the requested city and state.
2. **OSM building (Photon).** If Census has no match, a full-address search can resolve a unique OSM address or building. It must return the exact house number, the exact normalized street name, and the requested US city and state. Street-only results and neighboring house numbers are rejected, and multiple distinct matching points stay unresolved. For example, `3 Artisan Drive, Salem, NH` resolves to the apartment building; the point represents the building, not a specific apartment or entrance.
3. **Street-spelling repair.** If no building candidate exists, the city gazetteer (or Photon, when the city is not loaded) is searched for similarly named streets in the requested city and state. Street type and directional prefix must agree and name edits are bounded. If cross streets were extracted, each must have a similar local street whose bounding box is near the candidate; this is proximity evidence, not proof of an intersection. The unchanged house number is then geocoded again by Census, and a unique match is required. For example, `16 Shepherd Ave` with cross streets `Ivan Guile Road and Cole Street` can resolve to `16 SHEPARD AVE, SALEM, NH, 03079`.

Multiple plausible addresses, missing cross-street evidence, or provider failures leave `geocode: null`. A Photon street centroid is never returned as a house coordinate.

A house number said twice to be clear is often transcribed as one number: "eleven, one-one Henry Street" becomes `1111 Henry Street`. When none of these steps finds such a number (two or three digits repeated), the lookup is tried once more with the digits once. If that address exists, `address`, `houseNumber` and the summary use it (`11 Henry Street`); otherwise the number stays as transcribed.

### Streets without a house number

A transmission that names only a street can return an approximate pin with `precision: "street"` and `houseNumber: null`. It requires the exact normalized street name in the requested US town and state; similar names in other towns are rejected. The point is chosen near the center of the combined bounds of that street's mapped segments. This is not a measured midpoint of the street, nor the position of whoever was reported. With the gazetteer loaded, a street spoken without its road type is accepted when exactly one street in the city completes it.

### Intersections

When a transmission names two streets and no house number, the gazetteer is checked for the point where they meet, and the result has `precision: "intersection"`. Each spoken name may fit more than one street ("Broadway" for North and South Broadway); a pin is returned only when every pairing that actually meets does so at the same place, within 150 metres. Otherwise, and whenever the city is not loaded, the lookup falls back to the street pin above and the cross street is kept as text.

### Business names

A place name is used only if it appears in the source text; model-generated names are rejected. An explicit house number and street always take precedence over a business lookup, and a business result that conflicts with them leaves the coordinates unresolved. Bare numbers before a business name do not establish a house number.

Lookups check the local directory first, then the city gazetteer, then [Photon](https://github.com/komoot/photon):

- **Local directory (`Geocoding:Places`).** Entries match a name or alias exactly, ignoring case, and require a matching city and state. Their street addresses are geocoded with Census at runtime rather than hard-coded.
- **City gazetteer.** A name that exactly matches a single business in the city is selected directly. Several branches of the same name, or a close but inexact name, are passed to the LLM to choose using the transcript, and stay unresolved if it cannot.
- **Photon.** Used when the gazetteer has no match or the city is not loaded. Results must match the requested town, state, and US country code, and results with missing locality metadata are rejected (`NH` and `New Hampshire` are equivalent). Even a single fuzzy candidate is checked by the LLM against the business name and transcript before it is selected.

A successful match fills the address fields from the directory or provider. An unknown or uncertain name stays unresolved.

Photon's coverage is incomplete, which is why the directory is useful: a live query for the Salem, NH Dollar Tree returned only stores in other towns, so the repository ships a directory entry for it, verified against the [store locator](https://locations.dollartree.com/nh/salem/294-n-broadway-suite-4). Add your own known businesses and confirmed radio aliases in the same form:

```json
{
  "Name": "Example Business",
  "Aliases": ["confirmed radio nickname"],
  "Address": "123 Main Street, Salem, NH 03079",
  "HouseNumber": "123",
  "Street": "Main Street",
  "City": "Salem",
  "State": "NH",
  "PostalCode": "03079",
  "Source": "https://example.com/location"
}
```

Do not add speculative aliases for uncertain transcripts until the intended place is confirmed.

### Providers, limits, and privacy

- **What leaves the machine.** Only the extracted location is sent to Census and Photon, and only a city and state name to Overpass. The transcript is supplied only to the local Ollama model.
- **Overpass.** The public instance at `overpass-api.de` is a shared, free service. The server asks it for one city at a time, once a month per city, and waits 15 minutes after a failure and a day after a city is not found. Point `Geocoding:Gazetteer:Endpoint` at another instance if you cover many cities.
- **Rate limiting.** Calls to each provider are serialized and spaced at least one second apart per server process.
- **Caching.** Up to 1,000 query results per provider, including no-match results, are cached in memory for 24 hours. A restart clears the cache. Errors are not cached or retried automatically, and cached candidates are ranked afresh for each context.
- **Latency.** Automatic lookup can add the geocoding timeout, a second LLM call, and extra fallback requests to a response.
- **Query size.** Extracted queries over 500 characters are preserved in the response but not sent for lookup.
- **Photon.** The public instance at `photon.komoot.io` permits reasonable use, may throttle, and has no availability guarantee. Point `Geocoding:PlaceEndpoint` and `Geocoding:StreetEndpoint` at a private instance for sustained or high-volume use.
- **No map tiles.** This server returns coordinates only.

## GPU memory: sharing a card between Whisper and the LLM

These notes use an 8 GB GTX 1070 as the reference card. The numbers are estimates, not guaranteed fits.

- Measured on that card with two `large-v3-turbo-q5_0` Whisper instances (about 950 MB each): [`gemma4:e4b`](https://ollama.com/library/gemma4) uses 4,680 MB at an 8,192-token context and stays 100% on the GPU. With Whisper and the LLM working at the same time, the card peaked at 6,621 MB of 8,192 MB.
- A 7–8B Q4 model generally exceeds the remaining budget. CPU offloading allows larger models at lower speed, depending on system RAM.
- Keep `Whisper:InstancesPerModel` and `Whisper:MaxResidentModels` at `1` (the defaults) so extra Whisper copies do not consume the remaining VRAM. This trades transcription concurrency and model caching for memory. The installer always writes `InstancesPerModel: 1` and rewrites it on every update, so set a higher value again after updating if you want one.
- The installer subtracts `Address:ReservedVramMb` (default 4000 MB) and driver headroom before sizing the Whisper pool. This does not reserve memory at runtime. Set it to `0` when Ollama runs on another machine.
- If memory is still too tight, pull `qwen3:4b` (about 3.2 GB of VRAM at a 4,096-token context) and set `Address:Model` to it. `qwen3:1.7b` is smaller still.

To check a setup, run transcription and address extraction at the same time while watching `nvidia-smi`, and use `ollama ps` to confirm GPU placement.

[Ollama's hardware documentation](https://docs.ollama.com/gpu) lists the GTX 1070 as compute capability 6.1 and currently requires NVIDIA driver 570 or newer for that generation. This project does not install or update drivers.

If you change the CUDA toolkit after the initial setup, rerun the installer with `--rebuild-whisper` to recompile `whisper-server` against it.

## Development and testing

| Folder | Contents |
|---|---|
| `scripts/` | Install, update, uninstall, and release build scripts. Releases ship these, so their paths are fixed. |
| `tests/` | Offline tests against mock services; CI runs them. |
| `tests/live/` | Checks against a running server with the real model and geocoders. |
| `eval/` | Tools that score the server against labeled real calls; `eval/cases/` holds the labels. |

### Offline checks

These need only .NET, Python 3, and loopback sockets. They run against mock Whisper, Ollama, and geocoding services, so they do not download a model, need a GPU, or touch real services, `/etc`, or packages. GitHub Actions runs the same checks on every pull request and on pushes to `main` ([.github/workflows/ci.yml](.github/workflows/ci.yml)).

```bash
dotnet build
for f in scripts/*.sh tests/*.sh; do bash -n "$f"; done
python3 tests/test_address_endpoint.py    # endpoint contracts (v1 and v2), failure paths, Swagger, geocoding, caching
python3 tests/test_model_switch.py        # switching Whisper models evicts the old one before loading
python3 tests/test_admin.py               # settings UI API, live reload, and Parakeet routing (mock servers)
python3 tests/test_queue.py               # the web UI's Queue page: running, waiting, finished and abandoned requests
python3 tests/test_correction.py          # transcript correction: known fixes, LLM guards, failures
python3 tests/test_fire_terms.py          # "fire alarm" as a radio name, response levels, alarm/fire support
python3 tests/test_street_fallback.py     # building, street-repair and street-center fallbacks
python3 tests/test_gazetteer.py           # city street/business lists: repair, intersections, businesses, caching
python3 tests/test_ollama_setup.py        # installer: Ollama provisioning, install, update, rollback, migration
python3 tests/test_update.py              # self-update from the web UI: download, checksum, swap, rollback (mock GitHub)
python3 tests/test_eval_tools.py          # evaluation scripts: case builder, v2 requests, scoring, grounding
```

`test_street_fallback.py --centers-only` runs just the street-center checks.

### Releases

A release is a self-contained tarball per architecture (`openscanner-ai-linux-x64.tar.gz`, `openscanner-ai-linux-arm64.tar.gz`), plus `install.sh` and `SHA256SUMS`. To publish one, run the **Release** workflow from the Actions tab ([.github/workflows/release.yml](.github/workflows/release.yml)). Run from `main` it publishes `v<version>` as the latest release, which is what the install command fetches. Run from any other branch it publishes a pre-release, which installs ignore, so the pipeline can be tried safely.

Versions come from [Nerdbank.GitVersioning](https://github.com/dotnet/Nerdbank.GitVersioning): `version.json` sets the major and minor, and the patch number is the commit height. The running version is reported by `/health`.

To build and install a release from a checkout:

```bash
scripts/build_whisper.sh /tmp/whisper
scripts/package_release.sh linux-x64 dist --whisper-dir /tmp/whisper
scripts/install.sh --tarball dist/openscanner-ai-linux-x64.tar.gz
```

`tests/test_installer.sh` runs the real install, update, rollback, uninstall, and migration cycle against a tarball built from the checkout. It installs system-wide and replaces any existing install, so it only runs on CI ([.github/workflows/installer-test.yml](.github/workflows/installer-test.yml)) or with `--force` on a throwaway machine.

### Live checks

These run real transmissions against a running server with the real Ollama model, and most also need Census and Photon to be reachable. Each takes the server URL as an optional argument, defaulting to `http://127.0.0.1:8099`.

| Script | Checks |
|---|---|
| `tests/live/transmission.py` | Chatter filtering, traffic-stop parsing, fire dispatch, location-free medical calls |
| `tests/live/transmission_v2.py` | `/v2/transmission`: follow-ups inheriting a dispatched call, chatter with history, spoken locations winning, unrelated history left unlinked |
| `tests/live/address_dispatch.py` | Dispatch address extraction with automatic geocoding |
| `tests/live/channel_types.py` | Police and fire call-type allowlists and source-channel precedence |
| `tests/live/dispatch_identifier.py` | "Fire alarm" as a dispatch identifier versus actual alarm, fire, and medical calls |
| `tests/live/traffic_stop_shorthand.py` | Police shorthand traffic stops (business, registration state, plate) |
| `tests/live/partial_address.py` | Addresses with no spoken street type, and crash notifications |
| `tests/live/graymoor.py` | Correction of a misheard street name |
| `tests/live/shepherd.py` | Street-spelling repair using cross streets |
| `tests/live/artisan.py` | OSM building match when Census has no address |
| `tests/live/street_center.py` | Approximate pin for a street with no house number |

```bash
python3 tests/live/transmission.py http://127.0.0.1:8090
```

### Evaluating against real transmissions

`eval/evaluate_transmissions.py` scores the server against manually labeled calls from an OpenScanner support package. Extract `openscanner_backup.db` from the package first. The database is opened read-only. Reports include the original transcripts, so keep them with the support investigation.

**Single calls (`/transmission`)**

```bash
python3 eval/evaluate_transmissions.py /tmp/openscanner-transmissions.db \
  http://127.0.0.1:8090 /tmp/transmission-evaluation.json
```

- `eval/cases/transmission_support_cases.json` holds transmission IDs and human expectations (22 development and 8 held-out examples), so the matching support snapshot is required.
- Results with `qwen3:4b` on the 28 November 2026 support package. These are small samples, not production accuracy:

  | Set | Before the Phase 2 fixes | After |
  |---|---|---|
  | v1, 30 single calls | 27/30 (20/22 development, 7/8 held out) | 30/30 |
  | v2, 53 call sequences | 28/53 (22/41, 6/12) | 30/53 (23/41, 7/12) |

  All three v1 misses were stated motor-vehicle accidents classified as `other`, because the crash-notification rule was applied to every accident. In v2, the remaining errors are mostly linking a new dispatch to an unrelated earlier call, and chatter read as an incident. Linked v2 calls averaged 11.5 s on an 8 GB GTX 1070 shared with two Whisper instances. Turning on `ContextThink` got every case right on a 3-case synthetic check but took about 80 s per call, which is too slow for live traffic on that card.
- `gemma4:e4b` compared with `qwen3:4b` on the same package (`compare_configs.py`, Whisper off, 4 December 2026):

  | Set | `qwen3:4b` | `gemma4:e4b` |
  |---|---|---|
  | v1, 30 single calls | 30/30, p50 3.1 s | 29/30, p50 2.2 s |
  | v2, 53 call sequences | 33/53 (25/41, 8/12), p50 10.1 s | 32/53 (23/41, 9/12), p50 6.3 s |

  On v2, `gemma4:e4b` got more of the individual fields right: `callType` 23/31 against 18/30, `relatedCallId` 24/27 against 21/25, and `locationSource` 19/22 against 12/20. Its only v1 miss was a medical call it labeled `rescue`. It is less grounded, though: 5 of 34 summaries quote raw radio IDs (for example, "Radio 8640001 reports…"), which the grounding check flags.
- Each case also reports whether the summary is grounded (see below), without failing on it.

**Call sequences (`/v2/transmission`)**

```bash
# 1. Propose sequences: each is a call plus the earlier calls on its channel within 15 minutes.
python3 eval/build_sequence_cases.py /tmp/openscanner-transmissions.db /tmp/sequence-draft.json
# 2. Review /tmp/sequence-draft.json against /tmp/sequence-draft.review.md, fix labels, set "reviewed": true.
# 3. Score them.
python3 eval/evaluate_transmissions.py --v2 --cases /tmp/sequence-draft.json \
  /tmp/openscanner-transmissions.db http://127.0.0.1:8090 /tmp/sequence-evaluation.json
```

- The builder samples follow-ups, new incidents on a busy channel, chatter after an incident, and calls with no location, in a stable order, and holds out at most a quarter of them (default 55 cases, 15 held out). Labels are pre-filled from the insights OpenScanner already stored, which are model output: review every one.
- The `.review.md` file holds transcripts and must not be committed. The labels JSON holds no transcripts, but its location and summary labels name the addresses of real calls, so keep it with the support package rather than in a public repository. `eval/cases/transmission_sequence_cases.json` is the default only for private forks.
- A label can be one value, a list of accepted values, or `"any"` to skip that check. For `callType`, `null` means routine chatter, and a list containing `null` accepts either chatter or one of the listed types. A `null` location field must come back null. Each case can carry a `note` explaining the label.
- Requests are built the way OpenScanner is expected to build them: radio and talkgroup aliases from the `aliases` table, and the stored `callType` and `summary` of each history call. Older databases without `speakerChain`, insights or aliases still work.
- Scores are reported per split for: chatter vs. substantive, `callType`, `relatedCallId`, `locationSource`, location fields, summary grounding, required and forbidden summary words (`summaryMustMention`, `summaryMustNotMention`), response shape, and p50/p95 latency. Unreviewed cases are skipped unless `--include-drafts` is passed.
- **Grounding** is a heuristic check that every number and proper-noun-like word in a summary appears in the current call, the related call, or a radio alias. It catches invented house numbers, units and names, not paraphrase errors.
- `eval/cases/transmission_sequence_cases.json` stays empty in this repository for the reason above.

**Comparing configurations**

`eval/compare_configs.py` runs the evaluations once per configuration, each on its own server started from `bin/Debug` with Whisper disabled, and prints one table: pass counts per split, each metric, and p50/p95 latency. Models loaded in Ollama are unloaded before each configuration so timings are comparable. A model that is not installed is reported instead of being downloaded.

```bash
dotnet build
python3 eval/compare_configs.py /tmp/openscanner-transmissions.db /tmp/compare \
  --config baseline \
  --config think Address__ContextThink=true Address__TimeoutSeconds=600 \
  --config 8b Address__Model=qwen3:8b Address__ContextModel=qwen3:8b
```

Latency depends on whether the model fits in GPU memory next to Whisper. See [GPU memory](#gpu-memory-sharing-a-card-between-whisper-and-the-llm). Compare configurations on the hardware they will run on.

**Whisper vocabulary**

`eval/evaluate_vocabulary.py` measures whether putting a channel's own names in the Whisper prompt improves transcripts. There are no human transcripts, so it uses calls the geocoder matched to a numbered address and counts a transcript correct when it contains that street's name. Each channel's vocabulary (its named radio aliases and the 25 streets most often geocoded on it) is built only from calls before `--split`, and every test call must be later, so no call can put its own street in its prompt.

```bash
python3 eval/evaluate_vocabulary.py /tmp/openscanner-transmissions.db /path/to/recordings \
  http://127.0.0.1:8090 /tmp/street_cases.json /tmp/vocabulary.json --gazetteer data/gazetteer
```

On 120 Salem Fire and Police calls from 15–28 November 2026 (`large-v3-turbo-q5_0`, vocabulary from 20 October to 14 November):

| Whisper prompt | Street name correct | Street in the vocabulary | Street not in it |
|---|---|---|---|
| OpenScanner's built-in prompt | 87/120 | 36/53 | 51/67 |
| Built-in prompt + vocabulary | 89/120 | 39/53 | 50/67 |
| Channel prompt (below) | 90/120 | 39/53 | 51/67 |

The gains are names Whisper otherwise misspells ("Pellum Road" to Pelham Road, "styles road" to Stiles Road, "S.B." to South Broadway). The channel prompt broke none of the 120. Neither prompt's text appeared in transcripts of 100 clips under 3 seconds, where Whisper is most prone to repeating its prompt. The effect is small and limited to streets in the vocabulary, which covered 53 of the 120 test streets.

The channel prompt replaces the generic one. OpenScanner can build it per channel and send it as `prompt`, so no server change is needed:

```
<channel name> dispatch. <Fire|Police> radio. <named radio aliases>, <25 most frequent streets on the channel, spelled as in the city's gazetteer>. Copy, received, 10-4. Adam, Boy, Charles, David, Edward, Frank, Mary, Nora, Ocean, Paul, Robert, Sam.
```

The built-in prompt's military phonetics ("Kilo, Tango, Zulu, X-ray") do not match the APCO alphabet these dispatchers use.

To isolate classification from network availability, point the geocoding endpoints of an evaluation-only server at an unused local port. Location extraction is still checked, and geocoding returns null. Receiver and channel coordinates in the database are not incident coordinates and must not be used as such.

## License

MIT. See [LICENSE](LICENSE).
