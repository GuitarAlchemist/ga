# Pester 5 tests: pwsh -NoProfile -Command "Invoke-Pester Scripts/check-project-references.Tests.ps1 -Output Detailed"
BeforeAll {
    $script:Lint = Join-Path $PSScriptRoot 'check-project-references.ps1'
    function New-Fixture([hashtable]$Projects) {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ("prl-" + [guid]::NewGuid())
        foreach ($p in $Projects.Keys) {
            $path = Join-Path $dir $p
            New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
            Set-Content -LiteralPath $path -Value $Projects[$p]
        }
        $dir
    }
    function Proj([string]$Body = '') { "<Project Sdk=`"Microsoft.NET.Sdk`">$Body</Project>" }
    function Ref([string]$Inc, [string]$Attr = '') { "<ItemGroup><ProjectReference Include=`"$Inc`" $Attr/></ItemGroup>" }
    function Invoke-Lint($dir) {
        $out = & pwsh -NoProfile -File $script:Lint -Root $dir 2>&1 | Out-String
        [pscustomobject]@{ Code = $LASTEXITCODE; Out = $out }
    }
}
Describe 'check-project-references' {
    It 'passes on a clean acyclic graph' {
        $d = New-Fixture @{ 'A/A.csproj' = (Proj (Ref '..\B\B.csproj')); 'B/B.csproj' = (Proj) }
        $r = Invoke-Lint $d
        $r.Code | Should -Be 0; $r.Out | Should -Match 'Projects: 2 +ProjectReference elements: 1'
    }
    It 'ignores references inside XML comments' {
        $d = New-Fixture @{ 'A/A.csproj' = (Proj '<!-- <ProjectReference Include="..\Missing\M.csproj" /> -->') }
        $r = Invoke-Lint $d
        $r.Code | Should -Be 0; $r.Out | Should -Match 'ProjectReference elements: 0'
    }
    It 'fails on an unresolved unconditional target' {
        $d = New-Fixture @{ 'A/A.csproj' = (Proj (Ref '..\Missing\M.csproj')) }
        $r = Invoke-Lint $d
        $r.Code | Should -Be 1; $r.Out | Should -Match 'UNRESOLVED:[\s\S]*Missing'
    }
    It 'fails on a two-project cycle and on a self reference' {
        $d = New-Fixture @{ 'A/A.csproj' = (Proj (Ref '..\B\B.csproj')); 'B/B.csproj' = (Proj (Ref '..\A\A.csproj')) }
        (Invoke-Lint $d).Out | Should -Match 'CYCLES:'
        $s = New-Fixture @{ 'S/S.csproj' = (Proj (Ref 'S.csproj')) }
        (Invoke-Lint $s).Code | Should -Be 1
    }
    It 'fails on malformed XML' {
        $d = New-Fixture @{ 'A/A.csproj' = '<Project><ItemGroup></Project>' }
        $r = Invoke-Lint $d
        $r.Code | Should -Be 1; $r.Out | Should -Match 'MALFORMED XML:[\s\S]*A/A.csproj'
    }
    It 'reports but does not fail element-level conditional refs, even to missing targets' {
        $d = New-Fixture @{ 'A/A.csproj' = (Proj (Ref '..\Missing\M.csproj' 'Condition="''$(X)''==''1''"')) }
        $r = Invoke-Lint $d
        $r.Code | Should -Be 0; $r.Out | Should -Match 'UNEVALUATED[\s\S]*Missing'
    }
    It 'reports ItemGroup-level conditions, property paths and wildcards as unevaluated' {
        $body = '<ItemGroup Condition="$(Y)"><ProjectReference Include="..\Gone.csproj"/></ItemGroup>' +
                (Ref '$(Dir)\P.csproj') + (Ref '..\*\W.csproj')
        $r = Invoke-Lint (New-Fixture @{ 'A/A.csproj' = (Proj $body) })
        $r.Code | Should -Be 0; $r.Out | Should -Match 'unevaluated: 3'
    }
    It 'does not count a conditional ref toward cycles (static graph limit)' {
        $d = New-Fixture @{ 'A/A.csproj' = (Proj (Ref '..\B\B.csproj')); 'B/B.csproj' = (Proj (Ref '..\A\A.csproj' 'Condition="false"')) }
        (Invoke-Lint $d).Code | Should -Be 0
    }
    It 'accepts .fsproj sources and backslash separators' {
        $d = New-Fixture @{ 'A/A.fsproj' = (Proj (Ref '..\B\B.csproj')); 'B/B.csproj' = (Proj) }
        (Invoke-Lint $d).Code | Should -Be 0
    }
}
