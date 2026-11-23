# Tests of bounded_run.ps1. Run:  pwsh -NoProfile -File test_bounded_run.ps1 -Python <python.exe>     (exit 0 = all pass)
# The children are small Python programs: one allocates without end, one sleeps, one prints without end, one behaves.
param([Parameter(Mandatory)][string]$Python)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$tool = Join-Path $here 'bounded_run.ps1'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("bounded-run-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp | Out-Null
$script:fails = @()
function Check([string]$name, [bool]$cond, $detail = '') {
    if ($cond) { "PASS  $name" } else { "FAIL  $name  -- $detail"; $script:fails += $name }
}
function Child([string]$name, [string]$code) { $p = Join-Path $tmp $name; Set-Content -Path $p -Value $code -Encoding utf8; $p }
function Run([string[]]$command, [long]$mem, [double]$sec, [long]$outBytes, [string]$outFile = '') {
    $cf = Join-Path $tmp ("cmd-" + [Guid]::NewGuid().ToString('N') + ".json")
    [IO.File]::WriteAllText($cf, (ConvertTo-Json -InputObject @($command) -Compress))
    $a = @('-NoProfile', '-File', $tool, '-MemoryBytes', $mem, '-Seconds', $sec, '-OutputBytes', $outBytes, '-CommandFile', $cf)
    if ($outFile) { $a += @('-OutFile', $outFile) }
    $text = & pwsh @a 2>&1 | Out-String
    try { $text | ConvertFrom-Json } catch { [pscustomobject]@{ error = $text } }
}
try {
    $alloc = Child 'alloc.py' "import sys`na = []`nwhile True:`n    a.append(bytearray(16 * 1024 * 1024))`n    sys.stdout.write('%d\n' % len(a))`n    sys.stdout.flush()`n"
    $sleep = Child 'sleep.py' "import time`ntime.sleep(120)`n"
    $spew = Child 'spew.py' "import sys`nwhile True:`n    sys.stdout.write('x' * 65536)`n"
    $good = Child 'good.py' "import sys`nsys.stdout.write('ok')`nsys.exit(3)`n"

    $oa = Join-Path $tmp 'alloc.out'
    $r = Run @($Python, '-I', $alloc) 268435456 30 1048576 $oa
    Check 'a child that allocates past the ceiling is ended with memory' ($r.ended_by -eq 'memory') ($r | ConvertTo-Json -Compress)
    # what the child itself got: it prints a count after each 16 MiB block it was given
    $got = if (Test-Path $oa) { @(Get-Content $oa | Where-Object { $_ -match '^\d+$' }) } else { @() }
    $blocks = if ($got.Count) { [int]$got[-1] } else { -1 }
    Check 'the child was given no more memory than the ceiling (blocks of 16 MiB it reports)' ($blocks -ge 8 -and $blocks * 16777216 -le 268435456) "blocks $blocks"
    # the job's own peak counter includes the request that was refused, so it may pass the ceiling by less than one block
    Check 'the reported peak is within one block of the ceiling' ($r.peak_bytes -gt 100000000 -and $r.peak_bytes -lt 268435456 + 16777216) ($r | ConvertTo-Json -Compress)

    $r = Run @($Python, '-I', $sleep) 268435456 2 1048576
    Check 'a child that sleeps past the limit is ended with time' ($r.ended_by -eq 'time' -and $r.seconds -ge 2 -and $r.seconds -lt 10) ($r | ConvertTo-Json -Compress)

    $o = Join-Path $tmp 'spew.out'
    $r = Run @($Python, '-I', $spew) 268435456 30 1048576 $o
    Check 'a child that prints without end is ended with output' ($r.ended_by -eq 'output') ($r | ConvertTo-Json -Compress)
    Check 'its kept output is cut at the byte limit' ((Test-Path $o) -and (Get-Item $o).Length -eq 1048576 -and $r.output_bytes -ge 1048576) "file $((Get-Item $o -ErrorAction SilentlyContinue).Length), reported $($r.output_bytes)"

    $o2 = Join-Path $tmp 'good.out'
    $r = Run @($Python, '-I', $good) 268435456 30 1048576 $o2
    Check 'a well-behaved child returns its exit code' ($r.ended_by -eq 'exit' -and $r.exit_code -eq 3) ($r | ConvertTo-Json -Compress)
    Check 'and its output, byte for byte' ($r.output_bytes -eq 2 -and (Test-Path $o2) -and [IO.File]::ReadAllText($o2) -eq 'ok') ($r | ConvertTo-Json -Compress)
    Check 'and a peak and a time are reported' ($r.peak_bytes -gt 0 -and $r.seconds -ge 0) ($r | ConvertTo-Json -Compress)

    $r = Run @((Join-Path $tmp 'no-such-program.exe')) 268435456 5 1024
    Check 'a program that cannot be started is reported, not thrown' ($r.ended_by -eq 'not_started') ($r | ConvertTo-Json -Compress)

    # batch mode: many commands, one start of this script, each child still in its own job with the same limits
    $batch = @(
        @{ id = 'good'; command = @($Python, '-I', $good); out_file = (Join-Path $tmp 'b-good.out') },
        @{ id = 'sleep'; command = @($Python, '-I', $sleep); out_file = (Join-Path $tmp 'b-sleep.out') },
        @{ id = 'spew'; command = @($Python, '-I', $spew); out_file = (Join-Path $tmp 'b-spew.out') },
        @{ id = 'alloc'; command = @($Python, '-I', $alloc); out_file = (Join-Path $tmp 'b-alloc.out') },
        @{ id = 'good-again'; command = @($Python, '-I', $good); out_file = (Join-Path $tmp 'b-good2.out') }
    )
    $bf = Join-Path $tmp 'batch.json'; $rf = Join-Path $tmp 'batch-results.jsonl'
    [IO.File]::WriteAllText($bf, (ConvertTo-Json -InputObject $batch -Depth 4 -Compress))
    & pwsh -NoProfile -File $tool -MemoryBytes 268435456 -Seconds 2 -OutputBytes 1048576 -BatchFile $bf -ResultFile $rf 2>&1 | Out-Null
    $rows = if (Test-Path $rf) { @(Get-Content $rf | ForEach-Object { $_ | ConvertFrom-Json }) } else { @() }
    $by = @{}; foreach ($x in $rows) { $by[$x.id] = $x }
    Check 'batch: one result row per command, in order' ((@($rows | ForEach-Object id) -join ',') -eq 'good,sleep,spew,alloc,good-again') (@($rows | ForEach-Object id) -join ',')
    Check 'batch: each child is ended for its own reason' ($by['good'].ended_by -eq 'exit' -and $by['good'].exit_code -eq 3 -and $by['sleep'].ended_by -eq 'time' -and $by['spew'].ended_by -eq 'output' -and $by['alloc'].ended_by -eq 'memory') ($rows | ConvertTo-Json -Compress)
    Check 'batch: a child after a killed one runs normally and its output is kept' ($by['good-again'].ended_by -eq 'exit' -and $by['good-again'].exit_code -eq 3 -and (Test-Path (Join-Path $tmp 'b-good2.out')) -and [IO.File]::ReadAllText((Join-Path $tmp 'b-good2.out')) -eq 'ok') ($by['good-again'] | ConvertTo-Json -Compress)
}
finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
"`n$($script:fails.Count) failed"
exit $(if ($script:fails.Count) { 1 } else { 0 })
