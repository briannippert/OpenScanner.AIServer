# How it works

This page follows one radio call from the recording to a pin on the map. The call is an illustration put together from examples in the README.

Four things do the work, and each step is marked with the ones it uses:

| Mark | What it does |
|---|---|
| <span class="chip chip--info">SPEECH MODEL</span> | Hears the audio. Whisper by default, or NVIDIA Parakeet. |
| <span class="chip chip--warn">LANGUAGE MODEL</span> | Reads the transcript. Gemma, through Ollama, by default. |
| <span class="chip">MAP DATA</span> | The US Census and OpenStreetMap supply every coordinate. |
| <span class="chip chip--ok">RULES</span> | Ordinary code that checks what the models say, and drops what it can't support. |

OpenScanner asks for the transcript first (steps 1 to 3), then for the incident (4 to 8), and for a summary once several calls belong together (9).

## Transcript

### 1. A transmission is recorded

OpenScanner records one transmission and sends the clip to `/transcribe` as a 16 kHz mono WAV file. It can add what it knows about the channel: police or fire, its usual town, and when the call was recorded.

### 2. Speech becomes text

<span class="chip chip--info">SPEECH MODEL</span>

The model stays loaded between calls. Whisper is the default because it was [the most accurate on our test calls](accuracy.md). Parakeet is the faster choice.

```text title="Heard"
Tension Engine 1, smoke detector activation, 16 Shepherd Ave. Time 10-44.
```

### 3. Misheard words are corrected

<span class="chip chip--ok">RULES</span> <span class="chip chip--warn">LANGUAGE MODEL</span>

- **Times.** "10-44" becomes 10:44 only if it matches the clock when the call was recorded. Otherwise it may be a ten-code and is left alone.
- **Known fixes.** Your own list of phrases the speech model always gets wrong.
- **Suggestions.** The language model proposes word swaps, given radio vocabulary and the town's real street names. It never rewrites the transcript.

A suggestion is refused if it changes a number, doesn't sound like the original, or names a street the town doesn't have. If there are more than eight, all are ignored.

```text title="Corrected"
Attention Engine 1, smoke detector activation, 16 Shepherd Ave. Time 10:44.
```

## Incident

### 4. Chatter is set aside

<span class="chip chip--ok">RULES</span>

Calls made only of unit names and acknowledgments, such as "Rescue 1, Fire Alarm. Go ahead.", stop here without using the language model.

Confusing terms are also cleared up. In the Salem, NH area "Fire Alarm" is the name of the dispatch center, and a "still alarm" is a size of response. Neither means an alarm is ringing.

### 5. The facts are pulled out

<span class="chip chip--warn">LANGUAGE MODEL</span>

The model fills in a fixed form, limited by a JSON Schema. The call types depend on the channel, so a police channel can't report a medical call. For calls in sequence, `/v2/transmission` also gives it up to ten earlier calls from the channel.

| Field | From the example |
|---|---|
| Type | alarm |
| Status | dispatched |
| House number | 16 |
| Street | Shepherd Ave |

### 6. The answer is checked against the call

<span class="chip chip--ok">RULES</span>

- An "alarm" or "fire" needs words in the call that describe one. Here, "smoke detector activation" does.
- A business must have been said aloud. One copied from an example or another call is discarded.
- A unit such as "Rescue 2" isn't a place, and a bare number isn't an address.
- An ambulance taking a patient to the hospital counts as medical.

### 7. Follow-ups join their incident

<span class="chip chip--warn">LANGUAGE MODEL</span> <span class="chip chip--ok">RULES</span>

"Engine 1 on scene, nothing showing" means little alone. The model may link it to an earlier call, but the link stays only with shared evidence: the same radio, unit, street or name. Being on the same channel isn't enough.

If the model misses a link, the rules can make it when the same radio is still working a recent call. A linked call can then use the earlier one's address.

### 8. The place is found

<span class="chip">MAP DATA</span> <span class="chip chip--ok">RULES</span>

The server keeps a list of every named street and business in each town, downloaded from OpenStreetMap. What it looks for depends on what was said:

| Said | Result |
|---|---|
| **A numbered address** | Checked with the US Census, then OpenStreetMap buildings. If neither knows it, a similar-sounding local street is tried and checked with the Census again. The house number never changes. |
| **Two streets** | The corner where they meet. |
| **One street** | An approximate point, marked as such. |
| **A business** | Looked up in your own list, then the town's, then OpenStreetMap search. |

In the example, "16 Shepherd Ave" resolves to `16 SHEPARD AVE, SALEM, NH, 03079`.

A channel that covers several towns can be set up as a region. A call there is placed in the town it names, or the only one that has its street. If two places fit equally well, there is no pin.

### 9. The incident is summed up

<span class="chip chip--warn">LANGUAGE MODEL</span> <span class="chip chip--ok">RULES</span>

OpenScanner sends the calls it has grouped to `/v2/incident/summary` and gets a headline, a few sentences and a timeline.

Small models like to add a tidy ending. Any sentence with a number, name or outcome that no one said, such as "false alarm" or "the patient was stabilized", is removed. The status comes from the calls themselves.

## When a step fails

The work before it is kept:

- If correction fails, you get the transcript with your known fixes applied.
- If the incident step of a transcription fails, you still get the text.
- If a map service is down, you still get the incident, without a pin.

!!! warning "Don't rely on it for emergencies"
    Garbled audio can produce a wrong transcript that looks fine, and everything after it inherits the error.
