# Run with Windows PowerShell 5.1 for the built-in desktop speech synthesizer.
param(
    [Parameter(Mandatory = $true)][string]$WindWav,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$wind = (Resolve-Path -LiteralPath $WindWav).Path
$dir = New-Item -ItemType Directory -Path $OutputDirectory

function Write-Wave([string]$Name, [string[]]$Inputs) {
    & ffmpeg -nostdin -hide_banner -loglevel error -n @Inputs -map_metadata -1 -c:a pcm_s16le (Join-Path $dir.FullName "$Name.wav")
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg failed preparing $Name (exit $LASTEXITCODE)." }
}

$voice = [System.IO.Path]::Combine($dir.FullName, 'sapi-mono.wav')
Add-Type -AssemblyName System.Speech
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $synth.SelectVoice('Microsoft David Desktop')
    $synth.SetOutputToWaveFile($voice)
    $synth.Speak('The blue compass is packed. Check the trail map. We will meet at the creek before sunset.')
} finally {
    $synth.Dispose()
}

# All controls have identical timelines, including a partial final hop.
$frames = 576019
$ref = Join-Path $dir.FullName 'speech.wav'
$pan = "aresample=48000,volume=0.68,pan=stereo|c0=c0|c1=0.43*c0,adelay=62400S|62429S,apad,atrim=end_sample=$frames"
Write-Wave 'speech' @('-i', $voice, '-af', $pan)
Write-Wave 'bass' @('-f', 'lavfi', '-i',
    "aevalsrc=0.34*sin(2*PI*57*t)+0.018*sin(2*PI*420*t)|0.28*sin(2*PI*57*t-0.09)+0.022*sin(2*PI*570*t):s=48000",
    '-af', "atrim=end_sample=$frames")
Write-Wave 'diffuse-bass' @('-f', 'lavfi', '-i',
    "aevalsrc=0.15*sin(2*PI*(47*t+0.9*sin(2*PI*0.49*t)))+0.03*sin(2*PI*630*t)|0.12*sin(2*PI*(78*t+0.8*sin(2*PI*0.31*t)))+0.04*sin(2*PI*820*t):s=48000",
    '-af', "atrim=end_sample=$frames")

# One recorded wind bed, at controlled gains, under the same generated voice. These are mixes, not field speech.
foreach ($mix in @(@('light-mix', '0.40'), @('strong-mix', '2.0'), @('clipped-mix', '24'))) {
    $name, $gain = $mix
    $graph = "[1:a]aresample=48000,atrim=end_sample=$frames,asetpts=PTS-STARTPTS,volume=$gain" +
        "[w];[0:a][w]amix=inputs=2:duration=first:normalize=0"
    Write-Wave $name @('-i', $ref, '-ss', '50', '-i', $wind, '-filter_complex', $graph)
}
