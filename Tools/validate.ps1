<#
.SYNOPSIS
    Standard "Done means" validation gate for ORBIT (SLSKDONET).
.DESCRIPTION
    Runs the same core checks CI runs, in order:
      1. git diff --check (whitespace / conflict markers)
      2. dotnet build SLSKDONET.csproj (0 errors, warnings as errors)
      3. Architecture guard tests (Tests/SLSKDONET.Tests/Architecture/*)
      4. dotnet format analyzers (--verify-no-changes --severity error)
      5. Memory governance (when DOCS/memory/ is touched or -All)
.PARAMETER Filter
    Optional extra dotnet test --filter expression to run focused unit tests after Architecture guards.
.PARAMETER SkipFormat
    Skip dotnet format analyzers for quick local iteration (do not skip before pushing).
.PARAMETER All
    Always run memory governance even if DOCS/memory/ was not modified in the current diff.
#>
[CmdletBinding()]
param(
    [string]$Filter,
    [switch]$SkipFormat,
    [switch]$All
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

Push-Location $repoRoot
try {
    function Invoke-Step {
        param(
            [string]$Name,
            [scriptblock]$Action
        )
        Write-Host "`n==> $Name" -ForegroundColor Cyan
        $global:LASTEXITCODE = 0
        & $Action
        if ($LASTEXITCODE -ne 0) {
            throw "Step failed ($LASTEXITCODE): $Name"
        }
    }

    $inGitRepo = $false
    try {
        git rev-parse --is-inside-work-tree 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { $inGitRepo = $true }
    } catch {
        $inGitRepo = $false
    }

    if ($inGitRepo) {
        $hooksPath = (git config --get core.hooksPath 2>$null)
        if ($hooksPath -ne 'Tools/githooks') {
            Write-Host "`n[Tip] Repo git hooks are not enabled locally. Run: git config core.hooksPath Tools/githooks" -ForegroundColor Yellow
        }

        Invoke-Step 'Git diff hygiene (git diff --check)' {
            git diff --check
            if ($LASTEXITCODE -ne 0) { return }
            git diff --cached --check
        }
    } else {
        Write-Host "`n==> Git diff hygiene skipped (git metadata not accessible in current environment)" -ForegroundColor Yellow
    }

    Invoke-Step 'Build SLSKDONET.csproj' {
        dotnet build SLSKDONET.csproj -nologo
    }

    Invoke-Step 'Architecture guard tests' {
        dotnet test Tests/SLSKDONET.Tests/SLSKDONET.Tests.csproj -nologo --filter 'FullyQualifiedName~SLSKDONET.Tests.Architecture' --logger 'console;verbosity=minimal'
    }

    if ($Filter) {
        Invoke-Step "Focused unit tests ($Filter)" {
            dotnet test Tests/SLSKDONET.Tests/SLSKDONET.Tests.csproj --no-build -nologo --filter $Filter --logger 'console;verbosity=minimal'
        }
    }

    if (-not $SkipFormat) {
        Invoke-Step 'Analyzer verification (dotnet format analyzers)' {
            dotnet format analyzers SLSKDONET.csproj --verify-no-changes --severity error --no-restore
        }
    } else {
        Write-Host "`n==> Analyzer verification skipped (-SkipFormat)" -ForegroundColor Yellow
    }

    $runMemoryCheck = $All.IsPresent
    if (-not $runMemoryCheck -and $inGitRepo) {
        $changed = @(git status --porcelain -- DOCS/memory 2>$null)
        if ($changed.Count -gt 0) { $runMemoryCheck = $true }
    }
    if ($runMemoryCheck) {
        Invoke-Step 'Memory governance (Tools/validate-memory-governance.ps1)' {
            & (Join-Path $PSScriptRoot 'validate-memory-governance.ps1')
        }
    }

    Write-Host "`nAll validation checks passed." -ForegroundColor Green
}
finally {
    Pop-Location
}
