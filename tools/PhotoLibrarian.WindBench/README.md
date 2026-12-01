# Wind reduction benchmark (#317)

**Recommendation: keep the current wind control for all sources.** The coherence candidate retained more of the recorded left/right balance, but removed far less rumble on the available field-wind clip and severely attenuated diffuse bass. Bench results do not establish that any camera or microphone layout should use it. Mono, dual-mono and unverified stereo stay on the current filter. This does not change PhotoLibrarian, its package, or its dependencies.

## What was measured

The benchmark runs the linked `VideoAudioCleanup.cs` with only wind reduction enabled, unprocessed PCM, and an independent developer probe inspired by [Mirabilii and Habets, *Spatial Coherence-Aware Multi-Channel Wind Noise Reduction*](https://ieeexplore.ieee.org/document/9103994). This probe does not reproduce their estimator, which models the nonzero low-frequency coherence wind can exhibit at closely spaced microphones. Product baseline revision: `cad25d4c3e03d244bf009ec0cf1f6bc7076b8484`.

The candidate applies the same gain to each channel's corresponding bin without mixing channels. It estimates magnitude-squared coherence from auto- and cross-powers smoothed over 100 ms; the incoherence weight fades from full at 0.15 coherence to zero at 0.70. It uses a sine window, 50% overlap and the next power-of-two transform size at or above `sampleRate / 32`. A shared rumble gate weights 0–65 Hz fully and tapers to zero at 130 Hz, using both the fraction of energy below 3.5 kHz (smooth transition 15%–50%) and the low-band amplitude (125–550 PCM units). Attenuation reaches a 0.10 amplitude floor at full strength, tapering from 80 to 320 Hz, with 20 ms attack and 120 ms release. The constants were fixed before measuring the clips. `--independent-stereo` is a provenance assertion for source material, not automatic detection. The probe still rejects near-silent channels and effectively proportional copies, including duplicates. This check is not sufficient to detect processed or encoded dual-mono.

**Provenance (local copies only):**

| Source | Permission and role |
|---|---|
| [Argande102, *Wind on microphone*](https://freesound.org/people/Argande102/sounds/170439/) | [CC0](https://creativecommons.org/publicdomain/zero/1.0/). Author reports a [Zoom H1](https://www.zoom.co.jp/node/54/1000) with a built-in two-capsule X/Y option. Measured the public stereo HQ MP3 preview (not the login-only original); nonidentical channels, broadband correlation 0.72. This is exploratory field-wind evidence consistent with independent microphones, not proof of the actual input mode, capsule geometry, or absence of processing. No wind-speed or unclipped counterpart is documented; a clipping tag is not proof of original clipping. |
| [RWTH Aachen University / Christoph Nelke, Wind Noise Database 1.0](https://www.iks.rwth-aachen.de/en/research/tools-downloads/databases/wind-noise-database/) | MIT (`license.txt` in the archive). `outdoors/wind_normal.wav` (16 kHz) and `wind_strong.wav` (48 kHz, despite the dataset's general 16 kHz description) are real but separate mono recordings. The simultaneous varying-wind mock-phone pairs are 2 and 10 cm apart; they are wind from a lab setup, not outdoor evidence. |
| [Viveros-Muñoz and Guajardo Herrera, Real Binaural Speech Source Directivity Dataset](https://doi.org/10.5281/zenodo.20162598) | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Separate Roland CS-10EM microphones recorded with a Zoom H4n Pro. `M1-DoA90-Ori0.wav` and `M1-DoA270-Ori0.wav` are spatially annotated speech at 90° and 270°, both 1 m away. Compared each at native gain and with identical +24.08 dB pre-gain (no rail samples) in all three arms. |
| [Thiemann, Ito and Vincent, DEMAND 1.0](https://doi.org/10.5281/zenodo.1227121) | Dataset description specifies [CC BY-SA 3.0](https://creativecommons.org/licenses/by-sa/3.0/) for the recordings (the Zenodo license field says CC BY 4.0). `STRAFFIC_16k`, first 20 s of synchronous physical array channels 01/02, as real roadside ambience, not annotated microphone wind. |
| Local controls | Windows Microsoft David Desktop speech, gain/delay-panned; coherent bass and independent bass tones; three mixes of the same panned speech with the same stereo recorded wind bed, at different bed gains. The last mix saturates on PCM16 conversion. These are controlled or mixed inputs, not additional field captures. |

Screened out: the first four normal and first four strong phone clips in [Yang's CC BY 4.0 Wind Noise Dataset](https://doi.org/10.5281/zenodo.6687982) were mono. The Commons [London](https://commons.wikimedia.org/wiki/File:Rain_and_wind_in_London_2026_08_28.wav) and [Abisko](https://commons.wikimedia.org/wiki/File:20221229_-_Abisko_Turiststation_at_night_-_Wind_and_snow.wav) WAVs did not document independent, unprocessed microphone channels. [Audio Field's wind protection comparison](https://audio-field.com/wind-protection-comparison/) documents two independent Sennheiser pairs and gives permission for use, but the file-delivery page was inaccessible from this run. None of these were scored.

## Results (objective only)

Numbers are **dB changes from the unprocessed PCM**, not percentages of perceptual wind removed. The low band is DC to below 160 Hz, and the speech band is 160 to below 3,500 Hz (at transform bin centers). A lower speech-band level may be less noise, loss of voice or loss of ambience. Left/right energy and side/mid ratios describe spatial change, not subjective stereo quality. Each cell below is **current / coherence**.

| Input | Low-band change | Speech-band change | Left/right ratio change |
|---|---:|---:|---:|
| Zoom H1 preview, whole 80.17 s | −6.93 / −1.73 | −0.02 / −2.61 | −2.90 / +0.29 |
| Zoom 50–52 s, quieter (raw low −34.69 dBFS) | −8.36 / −1.42 | −0.03 / −1.90 | — |
| Zoom 58–60 s, louder (raw low −27.17 dBFS) | −7.97 / −1.75 | −0.03 / −2.14 | — |
| RWTH simultaneous lab pair, 2 cm | −1.41 / −3.13 | 0.00 / −0.32 | −0.59 / −0.96 |
| RWTH simultaneous lab pair, 10 cm | −1.11 / −3.14 | 0.00 / −0.42 | 0.00 / −0.12 |
| Wind bed + speech, light mix | −3.37 / −0.95 | 0.00 / −0.11 | +0.62 / +0.41 |
| Wind bed + speech, strong mix | −6.42 / −2.18 | −0.02 / −1.15 | −0.51 / +0.67 |
| Hard-clipped mix | −7.70 / −2.62 | −0.11 / −2.69 | −2.86 / +0.26 |
| Roadside ambience, DEMAND | −7.66 / −0.93 | −0.01 / −0.01 | −0.08 / −0.08 |
| Coherent bass control | −21.52 / 0.00 | −0.01 / 0.00 | −1.26 / 0.00 |
| Diffuse bass control | −4.07 / −19.29 | −0.01 / −0.01 | −13.67 / −3.53 |

- In the Zoom preview the low-band side/mid ratio changed by **+2.63 / −1.34 dB**. The roadside recording's broadband side/mid ratio changed by **−0.62 / −2.61 dB** even though the candidate retained more total bass. A shared gain limits one cause of image shift; it does not guarantee unchanged stereo width.
- The two real off-center speech clips were byte-identical across all arms at native gain. At +24.08 dB the 270° clip's low band fell **3.10 / <0.01 dB**; speech-band levels and left/right ratio moved by at most **0.03 dB** on either clip. The generated clean speech control lost **0.66 / 0.00 dB** of low-band energy, with no meaningful change in speech-band projection. In the light/strong mixes, active-speech-band reference SNR changed **+0.02 / +0.14 dB** and **+0.04 / +2.26 dB**, respectively. The candidate's projection onto the strong mix's clean speech fell **0.30 dB**. These metrics do not measure intelligibility or voice naturalness.
- The hard-clipped mix had **226,269** input rail samples, versus **4,364 / 10,919** after filtering. Fewer samples at the rails does not recover the flattened waveform or clipped words. The real RWTH mono files fell **12.02 dB** (normal) and **7.21 dB** (strong) in the low band. Both files and the strong file duplicated to stereo produced identical current/fallback WAV hashes. In the strong mono clip the current filter produced 73 output rail samples from an input with zero rails.
- Compute on the 80.17 s Zoom clip, Windows 11 Pro x64, Ryzen 9 9950X3D, .NET SDK 11.0.100 targeting .NET 8.0.34: current **266 ms** (262–325), coherence **259 ms** (252–332), unprocessed **<0.01 ms**. Managed allocations per pass were **27.4 / 13.6 MiB** and 24 B for unprocessed; process peak working sets through filtering were **81.6 / 67.2 MiB** and **38.6 MiB** for unprocessed. These are five passes per method in a fresh process with a one-second warm-up, no decoder/encoder, and PCM already loaded. The current path includes 997-frame packet adapter allocations; the probe buffers PCM I/O. Peak memory includes the runtime and harness. This is not a shipping memory or preview-latency comparison.

**Remaining gate:** No level-matched listening or human review was performed. Before considering a stronger filter, capture or obtain permissioned, native lossless stereo from independently documented compact and spaced microphones (capture chain, placement, gain/limiting and wind shielding recorded), with light and strong outdoor gusts, clean and wind-exposed off-center speech, and honest clipped examples. Compare unity and blind, level-matched versions for wind, word comprehension, naturalness, ambience and stereo width. Use one fixed gain per listening clip, anchored to the same annotated speech region and applied equally to both channels, with common headroom and no limiter. Do not select candidates that cut legitimate bass or narrow ambience in this review. If a candidate earns a product trial, verify decoded timeline/sync and preview/export equivalence there; this probe does not exercise video or AAC export.

## Reproduce locally

Run from the repo root in PowerShell. Requires .NET 8+ SDK, FFmpeg/ffprobe (8.1 used here), Windows `tar`, and Windows PowerShell 5.1 with the Microsoft David Desktop voice only for `New-Controls.ps1`. These are **developer-only** tools; no network access is needed to run the benchmark on acquired PCM. Keep all media and derivatives outside the checkout. Use new scratch/output directories on rerun.

```powershell
$tool = (Resolve-Path '.\tools\PhotoLibrarian.WindBench').Path
$data = New-Item -ItemType Directory -Path (Join-Path $env:TEMP 'photolibrarian-wind-317')
Push-Location $data.FullName
curl.exe -fLsS 'https://cdn.freesound.org/previews/170/170439_3145349-hq.mp3' -o argande102-preview.mp3
curl.exe -fLsS 'https://www.iks.rwth-aachen.de/fileadmin/user_upload/downloads/forschung/tools-downloads/wind_noise_database.zip' -o rwth.zip
curl.exe -fLsS 'https://zenodo.org/records/20162598/files/AudioRecordings.7z?download=1' -o AudioRecordings.7z
curl.exe -fLsS 'https://zenodo.org/records/20162598/files/metadata.csv?download=1' -o metadata.csv
curl.exe -fLsS 'https://zenodo.org/records/1227121/files/STRAFFIC_16k.zip?download=1' -o traffic.zip
Get-FileHash argande102-preview.mp3,rwth.zip -Algorithm SHA256
Get-FileHash AudioRecordings.7z,metadata.csv,traffic.zip -Algorithm MD5

ffmpeg -nostdin -n -i argande102-preview.mp3 -map 0:a:0 -map_metadata -1 -c:a pcm_s16le argande102.wav
tar -xf rwth.zip license.txt readme.txt outdoors audio_booth/varying_wind
$join = 'join=inputs=2:channel_layout=stereo:map=0.0-FL|1.0-FR'
foreach ($spacing in '2cm','10cm') {
    $mic = '.\audio_booth\varying_wind'
    ffmpeg -nostdin -n -i "$mic\mic1_$spacing.wav" -i "$mic\mic2_$spacing.wav" -filter_complex $join -map_metadata -1 -c:a pcm_s16le "lab-$spacing.wav"
}
ffmpeg -nostdin -n -i .\outdoors\wind_strong.wav -af 'pan=stereo|c0=c0|c1=c0' -map_metadata -1 -c:a pcm_s16le duplicate.wav
$speech = @('M1-DoA90-Ori0','M1-DoA270-Ori0')
foreach ($name in $speech) {
    tar -xf AudioRecordings.7z "$name.wav"
    ffmpeg -nostdin -n -i "$name.wav" -af volume=16 -map_metadata -1 -c:a pcm_s16le "$name-gained.wav"
}
tar -xf traffic.zip STRAFFIC/ch01.wav STRAFFIC/ch02.wav
ffmpeg -nostdin -n -i .\STRAFFIC\ch01.wav -i .\STRAFFIC\ch02.wav -filter_complex "$join,atrim=end_sample=320000" -map_metadata -1 -c:a pcm_s16le demand-traffic.wav
Pop-Location
```

Expected source checksums: preview SHA-256 `26D60E1D889CD6F00959F0513AF0AC0CC009BBE0F606D0B7DCCDC8FB888F7B61`, RWTH ZIP SHA-256 `D32BFA809CE4AB759613CE1ABAB3027A4E5E428B2E972D65DCE1F389114CC222`, binaural 7z/CSV MD5 `21AB4DEDC9FD79C537AA9D323854540B` / `72CC803C80E6228B580DCA24119FC153`, traffic ZIP MD5 `2EFA87262F272BBF9BA578088E81939C`.

```powershell
dotnet build $tool -c Release
$dll = Join-Path $tool 'bin\x64\Release\net8.0\PhotoLibrarian.WindBench.dll'
dotnet $dll --self-test
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File (Join-Path $tool 'New-Controls.ps1') `
    -WindWav (Join-Path $data.FullName 'argande102.wav') -OutputDirectory (Join-Path $data.FullName 'controls')
$out = New-Item -ItemType Directory -Path (Join-Path $data.FullName 'results')

function Compare-Wind([string]$Source, [string]$Reference) {
    $inputWav = Join-Path $data.FullName $Source
    $case = [IO.Path]::GetFileNameWithoutExtension($Source)
    foreach ($method in 'unprocessed','current','coherence') {
        $stem = Join-Path $out.FullName "$case-$method"
        $benchArgs = @($dll,$inputWav,"$stem.wav",$method)
        if ($method -eq 'coherence') { $benchArgs += '--independent-stereo' }
        if ($Reference) { $benchArgs += @('--reference',(Join-Path $data.FullName $Reference)) }
        $json = & dotnet @benchArgs
        if ($LASTEXITCODE -ne 0) { throw "WindBench failed for $Source ($method)." }
        $json | Set-Content "$stem.json"
    }
}

foreach ($case in 'argande102.wav','outdoors\wind_normal.wav','outdoors\wind_strong.wav','duplicate.wav',
        'lab-2cm.wav','lab-10cm.wav','demand-traffic.wav','controls\bass.wav','controls\diffuse-bass.wav','controls\clipped-mix.wav') {
    Compare-Wind $case
}
foreach ($name in $speech) {
    Compare-Wind "$name.wav" "$name.wav"
    Compare-Wind "$name-gained.wav" "$name-gained.wav"
}
foreach ($case in 'speech','light-mix','strong-mix') { Compare-Wind "controls\$case.wav" 'controls\speech.wav' }
```

The reproduction asserts eligibility only to exercise the candidate on the listed stereo samples and the fallback guard on mono/dual-mono. For other recordings omit `--independent-stereo` unless the capture is known to have separate microphone signals. Compare all variants of each case at the output PCM rate, unity gain, identical sample positions and with no extra encoding. The JSON reports the whole clip and consecutive two-second windows. Subtract the unprocessed metrics from each processed variant; an undefined ratio is `null`. Reference SNR and projection use a reference-only gate at −50 dBFS in the speech band, not a recognizer.

The tool checks the output header, sample count and sample order by reading the PCM back; the linked baseline also checks frame counts and timestamps at every packet boundary. `--self-test` exercises short and partial hops at 16/44.1/48 kHz, an identity transform, channel order/no crossfeed, an engaged mask, and exact fallbacks. `ffprobe -v error -show_entries stream=codec_name,channels,sample_rate,channel_layout,duration_ts -of compact <file>` can independently verify each format/frame count (standard PCM WAV uses implicit left/right order). Zoom input and outputs all contain 3,535,488 stereo frames at 44.1 kHz.
