# OpenScanner AI Server

[OpenScanner](https://briannippert.github.io/OpenScanner/) records police and fire radio. This server turns each transmission into a readable transcript, works out what is happening, and finds where. It runs on your own machine, so a Raspberry Pi doesn't have to do the heavy work.

## What it does

- **Transcribes** each clip with Whisper or NVIDIA Parakeet, keeping the model loaded so clips don't wait for it.
- **Corrects** misheard radio words and street names.
- **Describes the incident**: the type of call, its status and a short summary.
- **Finds the place** using the US Census and OpenStreetMap.
- **Connects follow-ups** to the call they belong to, and sums up the whole incident.

## Where to start

<div class="grid cards" markdown>

- **[How it works](how-it-works.md)**

    One radio call, followed through all nine steps.

- **[Accuracy and speed](accuracy.md)**

    How the speech models compare on real calls.

- **[Use it with OpenScanner](https://briannippert.github.io/OpenScanner/guide/ai-server/)**

    Connect the scanner to this server.

- **[Settings and API](https://github.com/briannippert/OpenScanner.AIServer#readme)**

    Every option, in the README.

</div>

## Install

You need a Linux machine running Ubuntu or Debian, with an NVIDIA graphics card or a fast processor. One command sets up the models and starts the service:

```bash
curl -fsSL https://github.com/briannippert/OpenScanner.AIServer/releases/latest/download/install.sh | bash
```

Then, in OpenScanner, go to **Settings → Transcription**, set **Backend** to **Remote** and enter this server's address.

## What leaves your machine

| Data | Where it goes |
|---|---|
| **Audio** | Never sent to an outside service. The clip is deleted after transcription. |
| **Transcripts** | Only to your own Ollama server. |
| **Extracted locations** | The US Census and Photon, an OpenStreetMap search service. |
| **Town names** | OpenStreetMap's Overpass service, to download street lists. |

Map data © [OpenStreetMap contributors](https://www.openstreetmap.org/copyright).
