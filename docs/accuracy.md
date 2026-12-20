# Accuracy and speed

## Speech models

Measured on 30 Salem, NH fire and police calls with a GTX 1070, a graphics card from 2016:

| Model | Addresses heard correctly | Average time per call | Graphics memory |
|---|---|---|---|
| **Whisper large-v3-turbo** (default) | 21 of 21 | 854 ms | about 950 MB |
| **Parakeet v2** | 20 of 21 | 315 ms | about 960 MB |
| **Parakeet v3** | 18 of 21 | 290 ms | about 890 MB |

Whisper is the default because it heard every address. Parakeet v2 takes about a third of the time, which helps most on a machine without a graphics card.

Parakeet v3 often drops the first words of a transmission, where the unit and address usually are. Whisper sometimes adds words that weren't said when it hears static.

## Transcript correction

On the same 30 calls, transcribed with Parakeet v2, the language model made 16 corrections, and we found none that were wrong. Correction adds about 0.6 seconds. With it, the middle call took 0.88 seconds in all.

!!! note "A small test from one area"
    Try your own recordings on the **Test** page of the server's web UI. It runs two models side by side.
