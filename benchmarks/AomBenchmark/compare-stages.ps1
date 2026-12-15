[CmdletBinding()]
param(
    [int]$Runs = 3,
    [string]$OutputPath = ""
)

$ErrorActionPreference = "Continue"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $PSScriptRoot "stage-results.md"
}

function Get-Median {
    param([double[]]$Values)

    $sorted = @($Values | Sort-Object)
    $count = $sorted.Count

    if ($count -eq 0) {
        return [double]::NaN
    }

    if ($count % 2 -eq 1) {
        return [double]$sorted[($count - 1) / 2]
    }

    return ([double]$sorted[$count / 2 - 1] + [double]$sorted[$count / 2]) / 2.0
}

function Get-Field {
    param([string]$Line, [string]$Name)

    if ($Line -match ([regex]::Escape($Name) + "=([^ ]+)")) {
        return $Matches[1]
    }

    return "n/a"
}

# Each row is an actual historical benchmark implementation. "default" follows
# the best path offered by that commit; "old-abi" keeps the original 5-import
# workload to isolate heap/session improvements from ABI import reductions.
$entries = @(
    [pscustomobject]@{ Group = "default"; Stage = 1; Commit = "17b77b7"; Mode = "aom"; Description = "Initial AOM reference counting, 5 imports, InvokeHandle"; Abi = "5 imports, InvokeHandle" },

    [pscustomobject]@{ Group = "default"; Stage = 2; Commit = "ca530c5"; Mode = "aom"; Description = "Typed delegates/caches, 5 imports, InvokeHandle"; Abi = "5 imports, InvokeHandle" },

    [pscustomobject]@{ Group = "default"; Stage = 3; Commit = "1fe983f"; Mode = "aom"; Description = "Heap map/fields, cycle fast path, 5 imports, InvokeHandle"; Abi = "5 imports, InvokeHandle" },

    [pscustomobject]@{ Group = "default"; Stage = 4; Commit = "775de7c"; Mode = "aom"; Description = "Composite new_child, 3 imports, InvokeHandle"; Abi = "3 imports, InvokeHandle" },

    [pscustomobject]@{ Group = "default"; Stage = 5; Commit = "568c6a3"; Mode = "aom"; Description = "Two-import new_child_with_weak + prepared exports"; Abi = "2 imports, prepared" },

    [pscustomobject]@{ Group = "default"; Stage = 6; Commit = "1e57381"; Mode = "aom"; Description = "Batched ABI added; fastest remains 2-import composite"; Abi = "2 imports, prepared" },

    [pscustomobject]@{ Group = "old-abi"; Stage = 4; Commit = "775de7c"; Mode = "aom-old"; Description = "Original 5-import step"; Abi = "5 imports, InvokeHandle" },

    [pscustomobject]@{ Group = "old-abi"; Stage = 5; Commit = "568c6a3"; Mode = "aom-old"; Description = "Original 5-import step"; Abi = "5 imports, prepared" },

    [pscustomobject]@{ Group = "old-abi"; Stage = 6; Commit = "1e57381"; Mode = "aom-old"; Description = "Original 5-import step"; Abi = "5 imports, prepared" },

    [pscustomobject]@{ Group = "batch"; Stage = 6; Commit = "1e57381"; Mode = "aom-batch"; Description = "Two-command table batch"; Abi = "1 batch import" },

    [pscustomobject]@{ Group = "batch"; Stage = 6; Commit = "1e57381"; Mode = "batch-many"; Description = "Four kind operations in one table batch"; Abi = "1 batch import, 4 ops" },

    [pscustomobject]@{ Group = "batch"; Stage = 6; Commit = "1e57381"; Mode = "kind4"; Description = "Four separate kind imports"; Abi = "4 imports, 4 ops" },

    [pscustomobject]@{ Group = "baseline"; Stage = 0; Commit = "1e57381"; Mode = "legacy"; Description = "Legacy Runtime.run linear-memory workload"; Abi = "no AOM" }
)

$commits = @($entries | ForEach-Object { $_.Commit } | Select-Object -Unique)
$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("yenrun-aom-stages-" + [Guid]::NewGuid().ToString("N"))
$worktrees = @{}
$timings = @{}
$lastLines = @{}

for ($i = 0; $i -lt $entries.Count; $i++) {
    $timings[$i] = New-Object System.Collections.Generic.List[double]
}

try {
    New-Item -ItemType Directory -Path $workRoot | Out-Null

    foreach ($commit in $commits) {
        $path = Join-Path $workRoot $commit
        & git -C $repo worktree add --detach $path $commit 2>&1 | Out-Null

        if ($LASTEXITCODE -ne 0) {
            throw "git worktree add failed for $commit"
        }

        $project = Join-Path $path "benchmarks\AomBenchmark\AomBenchmark.csproj"
        & dotnet build $project -c Release -warnaserror --nologo 2>&1 | Out-Null

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet build failed for $commit"
        }

        $worktrees[$commit] = $project
        Write-Host "Built $commit"
    }

    for ($round = 1; $round -le $Runs; $round++) {
        for ($i = 0; $i -lt $entries.Count; $i++) {
            $entry = $entries[$i]
            Write-Host ("Round {0}/{1}: stage {2} {3} ({4})" -f $round, $Runs, $entry.Stage, $entry.Mode, $entry.Commit)
            $output = & dotnet run --project $worktrees[$entry.Commit] -c Release --no-build -- $entry.Mode 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet run failed for stage $($entry.Stage) mode $($entry.Mode)"
            }

            $line = @($output | Where-Object { $_ -match "^mode=" }) | Select-Object -Last 1

            if (-not $line) {
                throw "No benchmark output for stage $($entry.Stage) mode $($entry.Mode)"
            }

            if ($line -notmatch "elapsedMs=([0-9.]+)") {
                throw "No elapsedMs in benchmark output: $line"
            }

            $timings[$i].Add([double]$Matches[1])
            $lastLines[$i] = [string]$line
        }
    }
}
finally {
    foreach ($commit in @($worktrees.Keys)) {
        & git -C $repo worktree remove --force $worktrees[$commit] 2>&1 | Out-Null
    }

    & git -C $repo worktree prune 2>&1 | Out-Null

    if (Test-Path $workRoot) {
        Remove-Item -Path $workRoot -Recurse -Force
    }
}

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("# AOM stage benchmark")
$lines.Add("")
$lines.Add(('- Repository: `{0}`' -f $repo))
$lines.Add(('- Latest benchmarked stage: `{0}`' -f ($entries | Select-Object -ExpandProperty Commit | Select-Object -Last 1)))
$lines.Add(("- Generated: {0}" -f (Get-Date).ToString("yyyy-MM-dd HH:mm:ss zzz")))
$lines.Add(("- Runs per row: {0}; median reported" -f $Runs))
$lines.Add("- Workload: 1,000,000 iterations per run.")
$lines.Add("- Elapsed times are machine-dependent; run on a quiet machine for cleaner numbers.")
$lines.Add("")
$lines.Add("## Default AOM path at each stage")
$lines.Add("")
$lines.Add("| Stage | Commit | Path | ABI | Median ms | Runs ms | Live objects | Slots | Heap bytes | Peak WS MB |")
$lines.Add("| --- | --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |")

$sections = @(
    @{ Title = ""; Group = "default" },
    @{ Title = "## Same 5-import workload across later stages"; Group = "old-abi" },
    @{ Title = "## Batch comparison (stage 6)"; Group = "batch" },
    @{ Title = "## Legacy baseline"; Group = "baseline" }
)

foreach ($section in $sections) {
    if ($section.Title -ne "") {
        $lines.Add("")
        $lines.Add($section.Title)
        $lines.Add("")
        $lines.Add("| Stage | Commit | Path | ABI | Median ms | Runs ms | Live objects | Slots | Heap bytes | Peak WS MB |")
        $lines.Add("| --- | --- | --- | --- | ---: | --- | ---: | ---: | ---: | ---: |")
    }

    for ($i = 0; $i -lt $entries.Count; $i++) {
        $entry = $entries[$i]

        if ($entry.Group -ne $section.Group) {
            continue
        }

        $median = Get-Median -Values $timings[$i].ToArray()
        $runsText = (($timings[$i] | ForEach-Object { $_.ToString("0.0", [Globalization.CultureInfo]::InvariantCulture) }) -join ", ")
        $line = $lastLines[$i]
        $peak = Get-Field -Line $line -Name "peakWorkingSet"
        $peakMb = "n/a"

        if ($peak -ne "n/a") {
            $peakMb = ([double]$peak / 1MB).ToString("0.0", [Globalization.CultureInfo]::InvariantCulture)
        }

        $row = '| {0} | `{1}` | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} |' -f `
            $entry.Stage, $entry.Commit, $entry.Description, $entry.Abi, `
            $median.ToString("0.0", [Globalization.CultureInfo]::InvariantCulture), $runsText, `
            (Get-Field -Line $line -Name "live"), (Get-Field -Line $line -Name "slots"), `
            (Get-Field -Line $line -Name "heapBytes"), $peakMb
        $lines.Add($row)
    }
}

$text = ($lines -join [Environment]::NewLine) + [Environment]::NewLine
Set-Content -Path $OutputPath -Value $text -NoNewline
Write-Host ""
Write-Host $text
Write-Host "Wrote $OutputPath"
