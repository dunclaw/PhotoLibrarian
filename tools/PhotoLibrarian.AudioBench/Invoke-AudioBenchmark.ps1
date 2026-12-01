# Requires PowerShell 7 and deliberately accepts only local inputs during a run.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Ffmpeg = 'ffmpeg.exe',
    [switch]$DeepFilterNet,
    [switch]$Transcribe
)

$ErrorActionPreference = 'Stop'
$inputs = (Resolve-Path -LiteralPath $InputDirectory).ProviderPath
$ff = (Get-Command $Ffmpeg -CommandType Application).Source
$dotnet = (Get-Command dotnet.exe -CommandType Application).Source
$sources = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'sources.json') -Raw | ConvertFrom-Json
foreach ($source in $sources) {
    if (($source.Scope -eq 'deep' -and !$DeepFilterNet) -or ($source.Scope -eq 'asr' -and !$Transcribe)) { continue }
    $path = Join-Path $inputs $source.File
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing pinned input: $path" }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $source.Sha256) { throw "SHA-256 mismatch: $path" }
}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a new output directory; previous evidence will not be overwritten.' }
$root = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$raw = (New-Item -ItemType Directory -Path (Join-Path $root 'pcm')).FullName
$listen = (New-Item -ItemType Directory -Path (Join-Path $root 'listening')).FullName
$metadata = (New-Item -ItemType Directory -Path (Join-Path $root 'metadata')).FullName
Copy-Item -LiteralPath (Join-Path $inputs 'sh.rnnn') -Destination $root
if ($Transcribe) { Copy-Item -LiteralPath (Join-Path $inputs 'ggml-tiny.en.bin') -Destination $root }

$project = Join-Path $PSScriptRoot 'PhotoLibrarian.AudioBench.csproj'
$build = Join-Path $root 'worker'
$worker = Join-Path $build 'PhotoLibrarian.AudioBench.dll'
$deep = Join-Path $inputs 'deep-filter.exe'
$checkpoint = Join-Path $inputs 'dfn3.tar.gz'
$baseline = Join-Path $PSScriptRoot '..\..\src\PhotoLibrarian.Core\Services\VideoAudioCleanup.cs'

function Invoke-Tool([string]$Exe, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $root
    if ($Exe -eq $dotnet) { $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1' }
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $peak = 0L
        while (!$process.HasExited) {
            # Refresh the OS high-water mark, not the instantaneous working set.
            $process.Refresh()
            try { $peak = [Math]::Max($peak, $process.PeakWorkingSet64) }
            catch [InvalidOperationException] { if (!$process.HasExited) { throw } }
            [void]$process.WaitForExit(10)
        }
        $clock.Stop()
        $outText = $stdout.GetAwaiter().GetResult()
        $errText = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "$(Split-Path $Exe -Leaf) exited $($process.ExitCode): $errText$outText" }
        [pscustomobject]@{ Out = $outText; Err = $errText; Seconds = $clock.Elapsed.TotalSeconds; PeakBytes = $peak }
    }
    finally { $process.Dispose() }
}

$buildResult = Invoke-Tool $dotnet @('build',$project,'-c','Release','-o',$build,'--nologo','-v','quiet',
    "-p:RestoreSources=$PSScriptRoot",'-p:NuGetAudit=false')
$buildResult.Out | Set-Content -LiteralPath (Join-Path $metadata 'worker-build.txt')
$ffVersion = (Invoke-Tool $ff @('-version')).Out
$ffVersion | Set-Content -LiteralPath (Join-Path $metadata 'ffmpeg-version.txt')
[pscustomobject]@{
    FFmpegSha256 = (Get-FileHash -LiteralPath $ff).Hash
    BaselineSourceSha256 = (Get-FileHash -LiteralPath $baseline).Hash
    RuntimeInfo = (Invoke-Tool $dotnet @('--info')).Out
    CPU = (Get-CimInstance Win32_Processor).Name
    OS = (Get-CimInstance Win32_OperatingSystem).Caption
    OSVersion = [Environment]::OSVersion.Version.ToString()
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $metadata 'environment.json')

function Convert-ToPcm([string]$InputFile, [string]$Name, [string]$Start = '0', [string]$Duration = '60') {
    $dest = Join-Path $raw "$Name.pcm"
    [void](Invoke-Tool $ff @('-hide_banner','-v','error','-ss',$Start,'-i',(Join-Path $inputs $InputFile),
        '-t',$Duration,'-vn','-map','0:a:0','-ar','48000','-ac','1','-f','s16le',$dest))
    $dest
}

$fan = Convert-ToPcm 'fan.mp3' 'noise-fan' '3' '12'
$crowd = Convert-ToPcm 'crowd.mp3' 'noise-crowd' '1' '12'
$music = Convert-ToPcm 'music.mp3' 'music' '0' '14'
$birds = Convert-ToPcm 'birds.mp3' 'ambience' '0' '14'
$park = Convert-ToPcm 'park-interview.mp3' 'field-park' '0' '20'
$camera = Convert-ToPcm 'camera.webm' 'field-camera' '30' '15'
$cases = [Collections.Generic.List[object]]::new()
$cases.Add(@{ Name = 'music'; Source = $music; Reference = $music })
$cases.Add(@{ Name = 'ambience'; Source = $birds; Reference = $birds })
$cases.Add(@{ Name = 'field-park'; Source = $park })
$cases.Add(@{ Name = 'field-camera'; Source = $camera })

foreach ($clip in $sources | Where-Object Kind -eq 'speech') {
    $speech = Convert-ToPcm $clip.File "read-$($clip.Id)"
    foreach ($scenario in @(@{ Name = 'steady'; Noise = $fan; Snr = '0' },
                           @{ Name = 'changing'; Noise = $crowd; Snr = '-3' })) {
        $name = "$($scenario.Name)-$($clip.Id)"
        $mixture = Join-Path $raw "$name.pcm"
        $stem = Join-Path $raw "$name-stem.pcm"
        [void](Invoke-Tool $dotnet @($worker,'mix',$speech,$scenario.Noise,$mixture,$stem,$scenario.Snr))
        $cases.Add(@{ Name = $name; Source = $mixture; Reference = $stem; Words = $clip.Text })
        if ($scenario.Name -eq 'steady') {
            $cases.Add(@{ Name = "clean-$($clip.Id)"; Source = $stem; Reference = $stem; Words = $clip.Text })
        }
    }
}

$pcmOptions = @('-f','s16le','-ar','48000','-ac','1')
$quiet = @('-hide_banner','-v','error')
$methods = @('unprocessed','current','rnnoise-family')
if ($DeepFilterNet) { $methods += 'deepfilternet3' }

function Prepare-Deep([string]$Source) {
    $padded = [IO.Path]::ChangeExtension($Source, '.padded.wav')
    [void](Invoke-Tool $ff ($quiet + $pcmOptions + @('-i',$Source,'-af','apad=pad_len=4800',$padded)))
    $padded
}

function Invoke-Filter([string]$Method, [string]$Source, [string]$Dest, [string]$Padded) {
    $samples = [long]((Get-Item -LiteralPath $Source).Length / 2)
    switch ($Method) {
        'unprocessed' { Invoke-Tool $ff ($quiet + $pcmOptions + @('-i',$Source,'-c:a','copy','-f','s16le',$Dest)) }
        'current' { Invoke-Tool $dotnet @($worker,'filter',$Source,$Dest) }
        'rnnoise-family' {
            $end = $samples + 480
            Invoke-Tool $ff ($quiet + $pcmOptions + @('-i',$Source,
                '-af',"apad=pad_len=4800,arnndn=model=sh.rnnn,atrim=start_sample=480:end_sample=$end",
                '-f','s16le',$Dest))
        }
        'deepfilternet3' {
            $temp = New-Item -ItemType Directory -Path "$Dest.dfn"
            $measure = Invoke-Tool $deep @('-m',$checkpoint,'-D','-o',$temp.FullName,$Padded)
            $wave = Join-Path $temp.FullName (Split-Path $Padded -Leaf)
            [void](Invoke-Tool $ff ($quiet + @('-i',$wave,'-af',"atrim=end_sample=$samples",'-f','s16le',$Dest)))
            $measure
        }
        default { throw "Unexpected filter: $Method" }
    }
}

function Measure-Level([string[]]$InputOptions, [double]$AnalysisGain = 0) {
    $volume = $AnalysisGain.ToString('F3', [Globalization.CultureInfo]::InvariantCulture)
    $result = Invoke-Tool $ff (@('-hide_banner','-nostats') + $InputOptions +
        @('-af',"volume=${volume}dB,ebur128=peak=true",'-f','null','NUL'))
    $summary = [regex]::Match($result.Err, '(?s)Summary:\s+.*?I:\s+(-?\d+\.\d+)\s+LUFS.*?True peak:\s+Peak:\s+(-?\d+\.\d+)\s+dBFS')
    if (!$summary.Success) {
        throw "Could not measure a finite peak for $($InputOptions[-1]). The file may be silent."
    }
    $lufs = [double]$summary.Groups[1].Value
    @{ Lufs = if ($lufs -gt -70) { $lufs }; Peak = [double]$summary.Groups[2].Value }
}

$results = [Collections.Generic.List[object]]::new()
$key = [Collections.Generic.List[object]]::new()
foreach ($case in $cases) {
    $padded = if ($DeepFilterNet) { Prepare-Deep $case.Source } else { '' }
    $rows = foreach ($method in $methods) {
        $result = Join-Path $raw "$($case.Name)-$method.pcm"
        [void](Invoke-Filter $method $case.Source $result $padded)
        if ($method -eq 'unprocessed' -and
            (Get-FileHash -LiteralPath $case.Source).Hash -ne (Get-FileHash -LiteralPath $result).Hash) {
            throw "Bypass changed canonical PCM: $result"
        }
        $argsForScore = @($worker,'score',$case.Source,$result)
        if ($case.Reference) { $argsForScore += $case.Reference }
        $score = (Invoke-Tool $dotnet $argsForScore).Out | ConvertFrom-Json
        if ($case.Name -like 'clean-*' -and $score.LagSamples -ne 0) {
            throw "Unexpected residual alignment: $($case.Name), $method, $($score.LagSamples) samples"
        }
        $levelOptions = $pcmOptions + @('-i',$result)
        $level = Measure-Level $levelOptions
        $initialLufs = $level.Lufs
        if ($null -eq $initialLufs) {
            # Boost the analysis only; the true raw integrated value remains below the meter's gate.
            $probeGain = -6 - $level.Peak
            $probe = Measure-Level $levelOptions $probeGain
            if ($null -eq $probe.Lufs) { throw "No gated loudness even after safe analysis gain: $result" }
            $initialLufs = $probe.Lufs - $probeGain
        }
        @{ Method = $method; Path = $result; Score = $score; Level = $level; InitialLufs = $initialLufs }
    }
    # Use one target per clip; lower it for every candidate if one would exceed -1 dBTP.
    $target = [double](($rows | ForEach-Object { $_.InitialLufs - $_.Level.Peak - 1.2 } |
        Measure-Object -Minimum).Minimum)
    $target = [Math]::Min(-23, $target)
    $labels = @(1..$methods.Count | Sort-Object { [Guid]::NewGuid() })
    $folder = (New-Item -ItemType Directory -Path (Join-Path $listen $case.Name)).FullName
    for ($pass = 0; $pass -lt 4; $pass++) {
        $highestPeak = [double]::NegativeInfinity
        for ($i = 0; $i -lt $rows.Count; $i++) {
            $row = $rows[$i]
            $row.Label = '{0:d2}' -f $labels[$i]
            $row.Wav = Join-Path $folder "$($row.Label).wav"
            $gain = $target - $row.InitialLufs
            for ($iteration = 0; $iteration -lt 5; $iteration++) {
                $gainText = $gain.ToString('F3', [Globalization.CultureInfo]::InvariantCulture)
                [void](Invoke-Tool $ff ($quiet + $pcmOptions + @('-y','-i',$row.Path,'-af',
                    "volume=${gainText}dB",'-c:a','pcm_f32le',$row.Wav)))
                $row.Matched = Measure-Level @('-i',$row.Wav)
                if ($null -eq $row.Matched.Lufs) { throw "Matched loudness is below the gate: $($row.Wav)" }
                $correction = $target - $row.Matched.Lufs
                if ([Math]::Abs($correction) -le 0.2) { break }
                # Absolute loudness gating can change after the first gain adjustment.
                $gain += $correction
            }
            if ([Math]::Abs($correction) -gt 0.2) {
                throw "Level matching did not converge for $($case.Name) $($row.Method)."
            }
            $highestPeak = [Math]::Max($highestPeak, $row.Matched.Peak)
        }
        if ($highestPeak -le -1) { break }
        $target -= $highestPeak + 1.2
    }
    if ($highestPeak -gt -1) { throw "Level matching exceeded -1 dBTP for $($case.Name)." }

    for ($i = 0; $i -lt $rows.Count; $i++) {
        $row = $rows[$i]
        $words = $null
        if ($Transcribe -and $case.Words) {
            $transcript = "$($case.Name)-$($row.Method).txt"
            [void](Invoke-Tool $ff ($quiet + @('-i',$row.Wav,'-af',
                "whisper=model=ggml-tiny.en.bin:language=en:queue=30:use_gpu=false:destination=$transcript",
                '-f','null','NUL')))
            $transcriptPath = Join-Path $root $transcript
            $words = (Invoke-Tool $dotnet @($worker,'words',$case.Words,$transcriptPath)).Out | ConvertFrom-Json
            Move-Item -LiteralPath $transcriptPath -Destination $metadata
        }
        $s = $row.Score
        $results.Add([pscustomobject][ordered]@{
            Case = $case.Name; Method = $row.Method; Samples = $s.Samples; LagSamples = $s.LagSamples
            SiSdrDb = $s.SiSdrDb; ProjectedGainDb = $s.ProjectedGainDb; TailGainDb = $s.TailGainDb
            InputRmsDbfs = $s.InputRmsDbfs; OutputRmsDbfs = $s.OutputRmsDbfs; ClippedSamples = $s.ClippedSamples
            RawLufs = $row.Level.Lufs; MatchedLufs = $row.Matched.Lufs; MatchedDbtp = $row.Matched.Peak
            WordErrors = $words.Errors; ReferenceWords = $words.Words
        })
        $key.Add([pscustomobject]@{ Case = $case.Name; Label = $row.Label; Method = $row.Method })
    }
}
$results | Export-Csv -LiteralPath (Join-Path $metadata 'quality.csv')
$key | Export-Csv -LiteralPath (Join-Path $metadata 'listening-key.csv')

# Repeat a wideband-noise mixture for a fixed 60 seconds; each invocation starts a fresh process.
$runtimeSource = Join-Path $raw 'runtime.pcm'
$seedCase = $cases | Where-Object Name -eq 'changing-a'
$seed = [IO.File]::ReadAllBytes($seedCase.Source)
$file = [IO.File]::Create($runtimeSource)
try {
    while ($file.Length -lt 5760000) { $file.Write($seed, 0, [Math]::Min($seed.Length, 5760000 - $file.Length)) }
}
finally { $file.Dispose() }
$padded = if ($DeepFilterNet) { Prepare-Deep $runtimeSource } else { '' }
$timings = foreach ($trial in 1..3) {
    foreach ($method in $methods) {
        $dest = Join-Path $raw "runtime-$trial-$method.pcm"
        $measure = Invoke-Filter $method $runtimeSource $dest $padded
        if ((Get-Item -LiteralPath $dest).Length -ne 5760000) { throw "Wrong timing output size: $dest" }
        if ($measure.PeakBytes -le 0) { throw "Did not observe a process working set: $method $trial" }
        [pscustomobject]@{
            Trial = $trial; Method = $method; AudioSeconds = 60; WallSeconds = $measure.Seconds
            CpuProcessPeakWorkingSetMiB = $measure.PeakBytes / 1MB
        }
    }
}
$timings | Export-Csv -LiteralPath (Join-Path $metadata 'timing.csv')
Write-Host "Evidence: $metadata"
Write-Host "Listening WAVs: $listen (keep metadata\listening-key.csv away from listeners)"
