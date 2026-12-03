[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Ymm4Path,

    [Parameter(Mandatory)]
    [System.Collections.IDictionary]$Projects,

    [Parameter(Mandatory)]
    [string]$OutputDirectory,

    [ValidateSet('MediaFoundation', 'NVEnc', 'AMF', 'FastExport')]
    [string[]]$Methods = @('MediaFoundation', 'NVEnc', 'AMF', 'FastExport'),

    [ValidateRange(1, 100)]
    [int]$Repeat = 1
)

$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 is required.' }

[Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
$strictUtf8 = [Text.UTF8Encoding]::new($false, $true)
$legacyEncoding = [Console]::OutputEncoding
if ($legacyEncoding.CodePage -eq 65001) { $legacyEncoding = [Text.Encoding]::GetEncoding(0) }

function ConvertFrom-ConsoleBytes([byte[]]$Bytes) {
    try { $strictUtf8.GetString($Bytes).TrimStart([char]0xFEFF) }
    catch [Text.DecoderFallbackException] { $legacyEncoding.GetString($Bytes) }
}

$writers = @{
    MediaFoundation = @{
        Type = 'YukkuriMovieMaker.Plugin.FileWriter.MediaFoundation.MFVideoFileWriterPlugin'
        Names = @('MediaFoundation出力', 'MediaFoundation output')
    }
    NVEnc = @{
        Type = 'NVEncVideoWriterPlugin.NvencVideoFileWriterPlugin'
        Names = @('NVENC プラグイン出力')
    }
    AMF = @{
        Type = 'AMFVideoWriterPlugin.AmfVideoFileWriterPlugin'
        Names = @('Radeon (AMF) プラグイン出力')
    }
    FastExport = @{
        Type = 'ParallelRender.ParallelRenderPlugin'
        Names = @('ParallelRender (並列描画 + NVENC)')
    }
}

$projectPaths = [ordered]@{}
foreach ($id in $Projects.Keys) {
    if ($id -cnotin @('tachie', 'video', 'effects')) { throw "Unknown project ID: $id" }
    $project = Get-Item -LiteralPath $Projects[$id]
    if ($project.PSIsContainer -or $project.Extension -ine '.ymmp') { throw "Expected a .ymmp file: $project" }
    if ($project.FullName -iin $projectPaths.Values) { throw "Duplicate project: $project" }
    $projectPaths.Add($id, $project.FullName)
}
if ($projectPaths.Count -eq 0) { throw 'Specify at least one project.' }
if ($Methods.Count -eq 0 -or @($Methods | ForEach-Object { $_.ToUpperInvariant() } | Select-Object -Unique).Count -ne $Methods.Count) {
    throw 'Specify at least one method and list each method only once.'
}

$exe = Get-Item -LiteralPath (Join-Path $Ymm4Path 'YukkuriMovieMaker.exe')
$version = $exe.VersionInfo.FileVersion
if ($version -ne '4.58.0.0') { throw "Expected YMM4 4.58.0.0, found $version." }
$settingsPath = Join-Path $exe.DirectoryName "user/setting/$version/YukkuriMovieMaker.VideoFileWriter.VideoFileWriterSettings.json"
$runRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$runName = 'run-{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [guid]::NewGuid().ToString('N').Substring(0, 8)
$runPath = Join-Path $runRoot $runName
$csvPath = Join-Path $runPath 'results.csv'

$gate = [Threading.Mutex]::new($false, 'YMM4FastVideoEncoder.MeasureExport')
$locked = $false
$failures = 0
try {
    try { $locked = $gate.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'Another export benchmark is running.' }
    if (Get-Process -Name 'YukkuriMovieMaker' -ErrorAction SilentlyContinue) { throw 'Close YMM4 before running the benchmark.' }

    $original = [IO.File]::ReadAllBytes($settingsPath)
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json -AsHashtable
    if ($settings['Plugin'] -isnot [string]) { throw "Missing Plugin field: $settingsPath" }

    New-Item -ItemType Directory -Path $runPath | Out-Null
    $backupPath = Join-Path $runPath 'VideoFileWriterSettings.original.json'
    [IO.File]::WriteAllBytes($backupPath, $original)
    Write-Host "Results: $runPath"

    try {
        foreach ($method in $Methods) {
            $writer = $writers[$method]
            foreach ($id in $projectPaths.Keys) {
                for ($trial = 1; $trial -le $Repeat; $trial++) {
                    $case = "$id-$method-$trial"
                    $output = Join-Path $runPath "$case.mp4"
                    $fastLog = Join-Path $runPath "$case.fastexport.log"
                    $startInfo = [Diagnostics.ProcessStartInfo]::new($exe.FullName)
                    $startInfo.WorkingDirectory = $exe.DirectoryName
                    $startInfo.UseShellExecute = $false
                    $startInfo.CreateNoWindow = $true
                    $startInfo.RedirectStandardOutput = $true
                    $startInfo.RedirectStandardError = $true
                    foreach ($argValue in @('--encode', $projectPaths[$id], '--output', $output)) {
                        $startInfo.ArgumentList.Add($argValue)
                    }
                    if ($method -eq 'FastExport') { $startInfo.Environment['PR_LOG'] = $fastLog }

                    if (Get-Process -Name 'YukkuriMovieMaker' -ErrorAction SilentlyContinue) { throw 'YMM4 was started during the benchmark.' }
                    $settings['Plugin'] = $writer.Type
                    [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 100 -Compress))
                    Write-Host "Exporting $case"

                    $clock = [Diagnostics.Stopwatch]::StartNew()
                    $process = [Diagnostics.Process]::Start($startInfo)
                    $stdoutBuffer = [IO.MemoryStream]::new()
                    $stderrBuffer = [IO.MemoryStream]::new()
                    try {
                        $stdoutTask = $process.StandardOutput.BaseStream.CopyToAsync($stdoutBuffer)
                        $stderrTask = $process.StandardError.BaseStream.CopyToAsync($stderrBuffer)
                        $process.WaitForExit()
                        $clock.Stop()
                        $exitCode = $process.ExitCode
                        $null = $stdoutTask.GetAwaiter().GetResult()
                        $null = $stderrTask.GetAwaiter().GetResult()
                        $stdout = ConvertFrom-ConsoleBytes ($stdoutBuffer.ToArray())
                        $stderr = ConvertFrom-ConsoleBytes ($stderrBuffer.ToArray())
                    }
                    finally {
                        $process.Dispose()
                        $stdoutBuffer.Dispose()
                        $stderrBuffer.Dispose()
                    }

                    Set-Content -LiteralPath (Join-Path $runPath "$case.stdout.txt") -Value $stdout -Encoding utf8 -NoNewline
                    Set-Content -LiteralPath (Join-Path $runPath "$case.stderr.txt") -Value $stderr -Encoding utf8 -NoNewline
                    $selection = [regex]::Match($stdout, '(?m)^(?:出力プラグイン|Output plugin): (?<name>[^\r\n]+)')
                    $actualWriter = $selection.Groups['name'].Value.Trim()
                    $status = if ($exitCode -ne 0) { 'encode_failed' }
                    elseif ($actualWriter -cnotin $writer.Names) { 'writer_unverified' }
                    elseif (-not (Test-Path -LiteralPath $output -PathType Leaf) -or (Get-Item -LiteralPath $output).Length -eq 0) { 'output_missing' }
                    elseif ($method -eq 'FastExport' -and (-not (Test-Path -LiteralPath $fastLog -PathType Leaf) -or
                        -not (Select-String -LiteralPath $fastLog -SimpleMatch 'Scene via commandline' -Quiet))) { 'parallel_unverified' }
                    else { 'ok' }

                    [pscustomobject]@{
                        Project = $id
                        Method = $method
                        Trial = $trial
                        Ymm4Version = $version
                        WriterType = $writer.Type
                        ActualWriter = $actualWriter
                        ExitCode = $exitCode
                        Status = $status
                        ElapsedMs = if ($status -eq 'ok') { [math]::Round($clock.Elapsed.TotalMilliseconds, 3).ToString('F3', [Globalization.CultureInfo]::InvariantCulture) }
                        Output = "$case.mp4"
                    } | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding utf8 -Append

                    if ($status -ne 'ok') {
                        $failures++
                        Write-Warning "$case failed validation: $status"
                    }
                }
            }
        }
    }
    finally {
        [IO.File]::WriteAllBytes($settingsPath, $original)
        Remove-Item -LiteralPath $backupPath
    }
}
finally {
    if ($locked) { $gate.ReleaseMutex() }
    $gate.Dispose()
}

if ($failures -gt 0) { throw "$failures export(s) failed validation. See $csvPath." }
Write-Host "Results: $csvPath"
