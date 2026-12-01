# Local video speech benchmark ([#318](https://github.com/dunclaw/PhotoLibrarian/issues/318))

This Windows developer experiment does not build the app, change **Enhance
speech**, or add anything to the solution, packaging, or runtime. No personal
library media, network processing, Python, or runtime downloads are needed.
Only the separate input-staging step accesses the network. All audio and model
bytes stay out of the repository.

## Recorded result: no ship

Keep the current opt-in filter. DeepFilterNet3 had the largest waveform-score
gains on these mixtures, but that did not carry over to the changing-noise
transcription proxy. Both neural candidates changed useful non-speech sound
more than the current filter. This is not a finding about human intelligibility
or naturalness: **no blind human listening occurred**.

| Method | Mean active SI-SDR gain vs bypass, steady / changing | Tiny.en word errors, steady / changing | 60 s wall time, median | Peak working set, max |
|---|---:|---:|---:|---:|
| Unprocessed | 0 / 0 dB | 20 / 25 | 0.035 s | 14.8 MiB |
| Current | +2.25 / +0.48 dB | 14 / 20 | 0.367 s | 29.1 MiB |
| RNNoise family | +1.13 / +1.40 dB | 20 / 27 | 0.261 s | 21.5 MiB |
| DeepFilterNet3 | +6.42 / +4.74 dB | 13 / 31 | 2.017 s | 55.9 MiB |

SI-SDR averages three mixtures per noise type. The word-error columns each
have only 27 reference words (two utterances by one speaker); insertions can
make the count exceed 27. All four had 0/27 on clean A/B. The measurements are
from Windows 11 Pro x64 build 26300, Ryzen 9 9950X3D, PowerShell 7.7.0, .NET SDK
11.0.100 and .NET 8.0.34 runtime. The linked baseline is from repository snapshot
`cad25d4c3e03d244bf009ec0cf1f6bc7076b8484`, source SHA-256
`f2ba137f7fe485651cd60bf62ce519b48421493fd716cd9ee64692b1bad7079a`.
See [all quality rows](quality-windows-x64.csv) and [all timing trials](timing-windows-x64.csv).

- Mean noise-only tail RMS fell by **4.1 / 1.0 dB** (steady / changing)
  with current, **25.4 / 13.9 dB** with the RNNoise-family model and
  **43.4 / 23.9 dB** with DeepFilterNet3. That is not equivalent to separating
  speech from noise during words.
- Music lost **0.9 / 8.3 / 25.0 LU** and bird ambience lost
  **1.4 / 13.6 / 29.7 dB RMS** with current / RNNoise-family / DeepFilterNet3
  respectively, before listening gain. DeepFilterNet3's raw bird result was
  below the loudness meter gate. Clean-speech SI-SDR ranged **30.7–32.2 dB**
  (current), **14.6–15.3 dB** (RNNoise family) and **17.3–40.5 dB**
  (DeepFilterNet3). The last engine tracked A/B closely, but not C.
- All 52 renders kept their canonical sample counts; each clean speech lag
  estimate was zero (one RNNoise-family mixture estimated -1 sample).
  All 39 non-DeepFilterNet renders were byte-identical across the two runs.
  At meter precision the 52 numbered listening WAVs had **0.0 LU within-case
  spread**, with a highest true peak of **-1.2 dBTP**. Only the street-camera
  excerpt contained rail samples (26 in bypass; 15 / 20 / 1 after the three
  filters); treat that excerpt as a field control, not a clean reference.

Do not treat this pilot as clearance to ship either neural model. Open gates
are the **official RNNoise checkpoint terms and an exact-model run**; a
broader, consented **blind human intelligibility/naturalness and ambience
panel**; and verified **co-recorded phone/camera speech plus steady noise**
alongside more independently verified changing-noise field clips. If a
candidate later clears those gates, test its native app integration, target
architectures, sync and **byte-identical prepared preview/export** before
replacing anything. Neither neural candidate was integrated into that path.

## Reproduce

Use x64 Windows, PowerShell 7, a .NET SDK that can build `net8.0` and the x64
.NET 8 runtime. Use FFmpeg 8.1 with `arnndn` and `ebur128`, and with `whisper`
for `-Transcribe`. The recorded executable was Gyan's `8.1-full_build`,
SHA-256 `d1e2a156261ecc675081943197a85f08f2868784a0af499171ede89353edad31`.
Other builds can differ. The evaluation uses bundled/system tools only for the
developer run, not as app requirements.

Review the provenance below before staging. From the repository root, stage
the public fixtures and all optional model comparators into a **new** local
directory. The Hugging Face dataset viewer issues temporary URLs; the stable
identity is the LibriSpeech utterance ID plus the pinned WAV hash. The viewer
subset was at `5be91486e11a2d616f4ec5db8d3fd248585ac07a`.

```powershell
$inputs = 'D:\Audio318\inputs'
$bench = Resolve-Path .\tools\PhotoLibrarian.AudioBench
New-Item -ItemType Directory -Path $inputs -ErrorAction Stop | Out-Null
$entries = Get-Content (Join-Path $bench 'sources.json') -Raw | ConvertFrom-Json
$endpoint = 'https://datasets-server.huggingface.co/first-rows?dataset=hf-internal-testing%2Flibrispeech_asr_dummy&config=clean&split=validation'
$rows = (Invoke-RestMethod $endpoint).rows
foreach ($entry in $entries) {
    $url = $entry.Url
    if ($entry.HubId) {
        $row = $rows[$entry.HubRow].row
        if ($row.id -ne $entry.HubId) { throw "LibriSpeech row changed: $($entry.HubId)" }
        $url = $row.audio[0].src
    }
    $file = Join-Path $inputs $entry.File
    curl.exe --fail --silent --show-error --location `
        --user-agent 'PhotoLibrarianAudioBenchmark/1.0 (github.com/dunclaw/PhotoLibrarian/issues/318)' `
        --output $file $url
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $file).Hash -ne $entry.Sha256) {
        throw "Failed to fetch the pinned bytes for $($entry.File)"
    }
}

# All remaining steps are local. Use new output paths for each run.
& (Join-Path $bench 'Invoke-AudioBenchmark.ps1') -InputDirectory $inputs `
    -OutputDirectory 'D:\Audio318\first' -Transcribe
& (Join-Path $bench 'Invoke-AudioBenchmark.ps1') -InputDirectory $inputs `
    -OutputDirectory 'D:\Audio318\full' -DeepFilterNet -Transcribe
```

`metadata\quality.csv` contains per-clip metrics, `timing.csv` contains every
timed trial, and `environment.json` identifies the baseline source and machine.
Only share the **numbered** `listening\` directory with listeners; keep
`metadata\listening-key.csv`, transcripts and `pcm\` private to the evaluator.
Keep fixture attribution with any shared derivatives. The files are prepared
for blinding; their existence is not evidence that listening happened.

## Fixture rights and scope

| Input | Licensed source and evaluation use |
|---|---|
| Speech A and B | [LibriSpeech, SLR12](https://www.openslr.org/12/), Vassil Panayotov et al., [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Two read excerpts from speaker 1272 (`1272-128104-0000`, `1272-128104-0001`) with corpus text. |
| Speech C | [VOiCES](https://registry.opendata.aws/lab41-sri-voices/) by SRI International and Lab41/In-Q-Tel, CC BY 4.0; PyTorch tutorial mirror of clean **source** `sp0307-ch127535-sg0042`, not the distant room recording. No scored transcript for C. |
| Steady bed | [Ambient Bathroom Fan](https://freesound.org/s/873739/) by loganzsound, [CC0](https://creativecommons.org/publicdomain/zero/1.0/), iPhone 15 Pro mono. Use 3–15 s. |
| Changing bed | [Busy Room Ambience / Small crowd / People talking in background](https://freesound.org/s/457043/) by Breviceps, CC0, Zoom H2n. Use 1–13 s. |
| Real field speech | [English Language](https://freesound.org/s/853187/) by Ismode, CC0, outdoor Zoom H5 interview, 0–20 s; [Street Interview.webm](https://commons.wikimedia.org/w/index.php?title=File:Street_Interview.webm&oldid=1238971934) by Danjuma Anthony, [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/), 30–45 s of the public VP9 240p transcode. Both contain real speech and field sound, with no clean counterpart; the street video's microphone and editing chain are unknown. Treat any redistributed adaptations of the latter as CC BY-SA 4.0, with credit and changes noted. |
| Music | [15-Second Strum](https://freesound.org/s/745885/) by ViraMiller, CC BY 4.0; use the first 14 s. This is a source-track control, not replacement music. |
| Useful ambience | [Morning Birds in a Quiet Urban Garden](https://freesound.org/s/798842/) by WhisperingEarth, CC0, phone recording; use the first 14 s. |

Freesound inputs are public high-quality MP3 previews, not the login-only
originals. The camera input is also transcoded. All inputs are converted to
mono 48 kHz signed 16-bit PCM. The six mixtures are **digital composites**
from human read speech and separately recorded fan or crowd beds; the speech
and noise were not captured together. Mixtures use the same headroom factor
for both stems with 0.75 s of noise alone at each end. Input SNR targets are
0 dB for fan and -3 dB for crowd over 20 ms reference windows within 35 dB
of the highest-energy window. The corresponding clean stem supplies the
clean-speech control. Winds, stereo coherence, and the AAC/MP4 path are
outside this benchmark.

## Engine rights: code and weights separately

| Engine | Code | Exact checkpoint and assessment |
|---|---|---|
| Current | Linked [VideoAudioCleanup.cs](../../src/PhotoLibrarian.Core/Services/VideoAudioCleanup.cs); `reduceWind: false`, `enhanceSpeech: true`; no app fork or alternate implementation. | No model. |
| Official Xiph RNNoise | [BSD-3-Clause](https://github.com/xiph/rnnoise/blob/904a876dce1f9ab8860c0a5000ed151f9f6eef58/COPYING) at v0.2 `904a876dce1f9ab8860c0a5000ed151f9f6eef58`. | No verified explicit terms for the official [v0.2 `0b50c45`](https://github.com/xiph/rnnoise/blob/904a876dce1f9ab8860c0a5000ed151f9f6eef58/model_version) or [main `0a8755…`](https://github.com/xiph/rnnoise/blob/70f1d256acd4b34a572f999a05c87bf00b67730d/model_version) weights; [Xiph's clarification issue](https://github.com/xiph/rnnoise/issues/284) had no maintainer answer. Neither checkpoint was downloaded or tested. Training-data terms are not weight terms. |
| RNNoise family | [FFmpeg `arnndn` at n8.1](https://github.com/FFmpeg/FFmpeg/blob/9047fa1b084f76b1b4d065af2d743df1b40dfb56/libavfilter/af_arnndn.c); the existing Gyan full executable enables GPL and version 3. This is a comparison backend, not a dependency proposal. | `somnolent-hogwash-2018-09-01/sh.rnnn` from [GregorR/rnnoise-models at `3eee541`](https://github.com/GregorR/rnnoise-models/tree/3eee541a283fd3b8f81b85b1748e3b9ccbefa04d). Its author separately states that the repository contents, except the README and tools, are not subject to copyright. This author declaration supports evaluating that model, not an SPDX license for other weights or replacement for a redistribution review. The [training provenance](https://github.com/GregorR/rnnoise-models/blob/3eee541a283fd3b8f81b85b1748e3b9ccbefa04d/somnolent-hogwash-2018-09-01/info.txt) is separate. This does **not** measure official Xiph v0.2. |
| DeepFilterNet3 | [v0.5.6 native x64 Windows CLI](https://github.com/Rikorose/DeepFilterNet/releases/tag/v0.5.6) at `978576aa8400552a4ce9730838c635aa30db5e61`; upstream MIT or Apache 2.0. | Explicit `-m` selects `DeepFilterNet3_onnx.tar.gz`, not whatever default was built into the release. Upstream [explicitly added model weights to the MIT/Apache 2.0 grant](https://github.com/Rikorose/DeepFilterNet/commit/7b14b895fe7fc42cab72b4a4c1e49c982bd6404b); the licensed revision and v0.5.6 contain the same Git blob `1c4f4ffe1015fbb4541433cf291234ca32338871`. Preserve the chosen license's notices if redistributed; a shipping native build would still require a transitive dependency/notice review. |
| Whisper tiny.en, measurement only | FFmpeg's `whisper` filter uses whisper.cpp; no transcription is needed for enhancement. | [OpenAI's explicit MIT grant for the weights](https://github.com/openai/whisper/blob/86098128c0b4f24f0e2aa2994de830614b474227/README.md#license); [whisper.cpp's GGML conversion](https://huggingface.co/ggerganov/whisper.cpp/tree/5359861c739e955e79d9a303bcbc70fb988958b1). CPU, English, no VAD, local WAVs only. |

## Measurement and listening protocol

- Bypass must match the canonical PCM byte-for-byte. The current filter must
  preserve PCM packet timestamps, durations and sample count. The neural
  comparators are padded and delay-compensated before count and clean-speech
  lag checks. No conditioned per-clip realignment is used to improve scores.
- Active-window SI-SDR measures waveform fidelity, not intelligibility. The
  output's signed projection onto the reference is converted to a gain in dB;
  for mixtures, tail RMS gain is relative to that same input's noise-only
  0.75 s tail. For music and ambience the unprocessed control is the reference.
  Blank metrics mean no reference, no finite ratio (including exact bypass),
  or no scored transcript. Field controls have no reference.
- Match each set with a single linear gain per WAV to -23 LUFS integrated
  where possible, lowering the common target to keep true peaks under -1 dBTP
  without limiting. Verify each result with FFmpeg's EBU R128 meter and retain
  original loudness and RMS in the CSV so matching cannot hide lost ambience.
  If raw loudness is below the meter's absolute gate, leave it blank; a
  separately boosted probe can initialize matching without inventing a raw
  LUFS value.
  Tiny.en word errors are only a machine intelligibility proxy for utterances
  A and B: casing and punctuation are ignored and `Mr.` equals `Mister`.
- Time three fresh single-process runs of each path on the same 60 s repeat
  of the changing-A mixture. Wall time includes process startup and PCM/WAV
  read/write; the DeepFilterNet CLI uses already padded WAV and its final crop
  is outside the timing. The measured peak working set is the highest observed
  OS-reported process high-water mark, including the host and model buffers,
  not incremental model memory. It is not a mobile or low-end CPU estimate.
- For a future blind panel, have listeners transcribe only one randomized
  candidate version of each excerpt before hearing others to limit learning.
  Separately rate naturalness (including pumping, warbling and lost syllables)
  and whether music and ambience remain useful. Use more consenting talkers
  and paired, unedited phone/camera clips with independently verified steady
  and changing noise; do not score unverified ASR text as ground truth.
