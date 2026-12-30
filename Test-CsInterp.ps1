<#
  Test-CsInterp.ps1 : runs the README examples against CsInterp and checks the results.

  Put it next to CsInterp.cs and run:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-CsInterp.ps1

  Options:
    -Exe path     test an existing CsInterp.exe instead of building one
    -SkipCom      do not touch the registry
    -KeepFiles    keep the temporary test folder
    -Quiet        only PASS / FAIL lines, without sources and program output
    -NoMessageBox skip the message box test (it waits for you to click OK)

  It builds and writes its sample files in a new folder under TEMP and deletes
  that folder at the end. The COM tests register for the current user and
  unregister afterwards. They are skipped if CsInterp is already registered.

  Not covered: --register --machine and regasm (both need elevation).
#>
param(
    [string]$Exe,
    [switch]$SkipCom,
    [switch]$KeepFiles,
    [switch]$Quiet,
    [switch]$NoMessageBox
)

$ErrorActionPreference = 'Continue'
$onWindows = $env:OS -eq 'Windows_NT'
$script:pass = 0
$script:fail = 0
$script:skip = 0

$work = Join-Path ([IO.Path]::GetTempPath()) ('csinterp-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

function Section($name) { Write-Host "`n== $name" -ForegroundColor Cyan }

function Skip($name, $why) {
    $script:skip++
    Write-Host "  SKIP  $name ($why)" -ForegroundColor Yellow
}

function Report($name, $ok, $detail) {
    if ($ok) {
        $script:pass++
        Write-Host "  PASS  $name" -ForegroundColor Green
    } else {
        $script:fail++
        Write-Host "  FAIL  $name" -ForegroundColor Red
        Write-Host ("        " + ($detail -replace "`n", "`n        "))
    }
}

# Prints a block of text indented under the current example.
function Show-Text($text, $color) {
    if ($Quiet -or -not $text) { return }
    foreach ($line in ($text -split "`r?`n")) { Write-Host "      $line" -ForegroundColor $color }
}

function Write-Sample($name, $text) {
    Set-Content -Path (Join-Path $work $name) -Value $text -Encoding ASCII
    if (-not $Quiet) {
        Write-Host "`n  --- $name ---" -ForegroundColor Magenta
        Show-Text $text 'Gray'
    }
}

# Runs a program, returns its combined output and exit code.
function Invoke-Tool($file, $arguments, $stdin) {
    if ($null -ne $stdin) { $raw = $stdin | & $file @arguments 2>&1 }
    else { $raw = & $file @arguments 2>&1 }
    $code = $LASTEXITCODE
    $text = (($raw | ForEach-Object { "$_" }) -join "`n")

    # Echo the command and what it wrote to the console.
    if (-not $Quiet) {
        $shown = @($arguments | ForEach-Object { if ("$_" -match '[\s$();]') { "'" + ("$_" -replace "'", "''") + "'" } else { "$_" } })
        if ((Split-Path $file -Leaf) -eq 'mono') { $command = $shown -join ' ' }
        else { $command = (@(Split-Path $file -Leaf) + $shown) -join ' ' }
        Write-Host "`n  > $command" -ForegroundColor White
        if ($stdin) { Show-Text (($stdin | ForEach-Object { "< $_" }) -join "`n") 'DarkGray' }
        Show-Text $text 'Yellow'
        Write-Host "      (exit $code)" -ForegroundColor DarkGray
    }
    return @{ Text = $text; Code = $code }
}

# Runs CsInterp and checks the exit code and (optionally) a regex on the output.
function Check($name, $arguments, $pattern, $code = 0, $stdin = $null) {
    if ($onWindows) { $r = Invoke-Tool $Exe $arguments $stdin }
    else { $r = Invoke-Tool 'mono' (@($Exe) + $arguments) $stdin }
    $ok = ($r.Code -eq $code) -and ((-not $pattern) -or ($r.Text -match $pattern))
    Report $name $ok "expected exit $code and /$pattern/`ngot exit $($r.Code):`n$($r.Text)"
}

$startFolder = (Get-Location).Path
Push-Location $work
try {
    # ------------------------------------------------------------------ Build
    Section 'Build'
    if ($Exe) {
        # Relative paths are relative to the folder the script was started from.
        if (-not [IO.Path]::IsPathRooted($Exe)) { $Exe = Join-Path $startFolder $Exe }
        $Exe = (Resolve-Path $Exe -ErrorAction Stop).Path
    } else {
        if (-not $onWindows) { throw 'Building needs Windows. Pass -Exe.' }
        $source = Join-Path $PSScriptRoot 'CsInterp.cs'
        if (-not (Test-Path $source)) { throw "CsInterp.cs not found next to this script" }
        $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
        if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }

        $Exe = Join-Path $work 'CsInterp.exe'
        $r = Invoke-Tool $csc @('/nologo', "/out:$Exe", $source)
        Report 'build exe' ($r.Code -eq 0) $r.Text
        if ($r.Code -ne 0) { throw 'Build failed' }

        $dll = Join-Path $work 'CsInterp.dll'
        $r = Invoke-Tool $csc @('/nologo', '/target:library', "/out:$dll", $source)
        Report 'build dll' ($r.Code -eq 0) $r.Text
    }

    # ----------------------------------------------------------- Sample files
    Write-Sample 'args.csx' 'Print(Args.Length + ":" + Args[0] + Args[1]);'

    Write-Sample 'helpers.csx' 'string Helper() { return "helper loaded"; }'

    Write-Sample 'sample.csx' @'
#r "System.Windows.Forms.dll"
#load "helpers.csx"
using System.Globalization;

int Square(int n) { return n * n; }      // top level method
class Point { public int X; }            // top level type

var p = new Point { X = Square(4) };
Print(p.X);
Print(Helper());
Print(Expand("$([System.Environment]::MachineName)").Length > 0);
p.X + 1                                  // no semicolon: this is the result
'@

    Write-Sample 'result.csx' @'
var p = 16;
Print(p + 1);
'@

    Write-Sample 'program.cs' @'
using System;
class Program
{
    static int Main(string[] args) { Console.WriteLine("main " + args.Length); return 7; }
}
'@

    Write-Sample 'globals.csx' @'
V.answer = 42;
Print("V=" + V.answer);
Print(new[] { 1, 2, 3 });
Print("Expand=" + Expand("$([MSBuild]::Add(2,3))"));
Print("Eval=" + ((int)Eval("$([System.Math]::Max(4,9))") + 1));
'@

    Write-Sample 'namespaces.csx' @'
var list = new List<string> { "a" };
var sb = new StringBuilder("b");
Print(Path.GetExtension("x.txt") + list.First() + sb + Regex.IsMatch("abc", "b"));
'@

    Write-Sample 'language.csx' @'
void Ok(bool condition, string name) { Print((condition ? "ok " : "BAD ") + name); }

var a = 6; int b = 4;
Ok(a / b == 1 && (double)a / b == 1.5 && a % b == 2 && (a << 1) == 12, "operators");
if (a > b) Ok(true, "if"); else Ok(false, "if");
int sum = 0; for (int i = 0; i < 5; i++) sum += i; Ok(sum == 10, "for");
foreach (var n in new[] { 1, 2 }) sum += n; Ok(sum == 13, "foreach");
int w = 0; while (w < 3) w++; Ok(w == 3, "while");
do w--; while (w > 0); Ok(w == 0, "do");
switch (a) { case 6: Ok(true, "switch"); break; default: Ok(false, "switch"); break; }

bool cleaned = false;
try { throw new ArgumentException("x"); }
catch (ArgumentException ex) { Ok(ex.Message == "x", "try catch throw"); }
finally { cleaned = true; }
Ok(cleaned, "finally");

using (var reader = new StringReader("line")) Ok(reader.ReadLine() == "line", "using");
var gate = new object(); lock (gate) { Ok(true, "lock"); }

int counter = 0; Action bump = () => counter++; bump(); bump();
Ok(counter == 2, "lambdas and closures");

var map = new Dictionary<string, int> { { "one", 1 } };
Ok(map["one"] == 1, "generics and initializers");
var grid = new int[2, 2]; grid[1, 1] = 5; Ok(grid[1, 1] == 5, "arrays");
var anon = new { Name = "n", Size = 2 }; Ok(anon.Name + anon.Size == "n2", "anonymous objects");
Ok(new[] { 3, 1, 2 }.Where(x => x > 1).OrderBy(x => x).Sum() == 5, "linq");

var items = new System.Collections.ObjectModel.ObservableCollection<int>();
int changes = 0; items.CollectionChanged += (s, e) => changes++; items.Add(1);
Ok(changes == 1, "events");

void Twice(ref int v) { v *= 2; }
int r = 21; Twice(ref r); int parsed; int.TryParse("5", out parsed);
Ok(r == 42 && parsed == 5, "ref and out");

int Total(params int[] xs) { return xs.Sum(); }
Ok(Total(1, 2, 3) == 6, "params");
int Inc(int v, int by = 10) { return v + by; }
Ok(Inc(1) == 11, "optional parameters");

enum Color { Red, Green }
Ok(Color.Green.ToString() == "Green" && (int)Color.Green == 1, "enums");

class Account
{
    public static int Created;
    private int balance;
    public string Owner { get; set; }
    public Account(string owner) { Owner = owner; Created++; }
    public void Deposit(int amount) { balance += amount; }
    public int Balance { get { return balance; } }
    public static string Kind() { return "account"; }
}
var acc = new Account("me"); acc.Deposit(5);
Ok(acc.Owner == "me" && acc.Balance == 5 && Account.Created == 1 && Account.Kind() == "account", "classes");

static string Title { get { return "t"; } }
Ok(Title == "t", "top level property");

var doubled = new[] { 1, 2 }.Select(x => x * 2);
List<int> typed = doubled.ToList();
Ok(typed.Sum() == 6, "lambda results convert to typed list");
int big = int.MaxValue; big++; Ok(big == int.MinValue, "overflow wraps");
'@

    Write-Sample 'deep.csx' @'
int Down(int n) { return Down(n + 1); }
Down(0);
'@

    Write-Sample 'boom.csx' 'throw new InvalidOperationException("boom");'
    Write-Sample 'syntax.csx' 'var x = (1;'
    Write-Sample 'ret.csx' 'return 5;'

    Write-Sample 'post.csx' 'Print("post ran");'
    Write-Sample 'build.proj' @'
<Project DefaultTargets="Build">
  <PropertyGroup>
    <Cfg Condition="'$(Cfg)' == ''">Debug</Cfg>
  </PropertyGroup>
  <Target Name="Init">
    <Message Text="Configuration: $(Cfg)" />
  </Target>
  <Target Name="Build" DependsOnTargets="Init">
    <Script><![CDATA[ Print("Building " + Expand("$(Cfg)")); ]]></Script>
    <Script File="post.csx" Condition="Exists('post.csx')" />
  </Target>
</Project>
'@

    Write-Sample 'cond.proj' @'
<Project DefaultTargets="T">
  <PropertyGroup><N>5</N></PropertyGroup>
  <Target Name="T">
    <Message Text="c1" Condition="$(N) == 5 and $(N) != 4" />
    <Message Text="c2" Condition="$(N) &lt; 6 and $(N) &gt; 4" />
    <Message Text="c3" Condition="$(N) &lt;= 5 and $(N) &gt;= 5" />
    <Message Text="c4" Condition="(false or true) and !false" />
    <Message Text="c5" Condition="!Exists('no-such-file')" />
    <Message Text="WRONG" Condition="$(N) == 6" />
  </Target>
</Project>
'@

    Write-Sample 'msgbox.csx' @'
using System.Windows.Forms;

var answer = MessageBox.Show(
    "Hello from CsInterp!\nClick OK to continue the tests.",
    "CsInterp test",
    MessageBoxButtons.OK,
    MessageBoxIcon.Information);
Print("MessageBox returned " + answer);
'@

    Write-Sample 'example.xml' @'
<?xml version="1.0" encoding="utf-8"?>
<Scripts>
  <Script><![CDATA[
    class Greeter { public string Greet(string who) { return "Hello, " + who; } }
    var name = Expand("$(Name)");
    if (name.Length == 0 && 1 < 2) name = "from XML";
  ]]></Script>
  <Script><![CDATA[
    Print(new Greeter().Greet(name));
    Print("squares: " + string.Join(", ", Enumerable.Range(1, 5).Select(n => n * n)));
  ]]></Script>
</Scripts>
'@

    Write-Sample 'broken.xml' @'
<Scripts>
  <Script><![CDATA[
    var a = (1;
  ]]></Script>
</Scripts>
'@

    $before = @(Get-ChildItem -Path $work -Recurse -File | ForEach-Object { $_.FullName })

    # ----------------------------------------------------------- Command line
    Section 'Command line'
    Check 'script with arguments'  @('args.csx', 'a', 'b') '^2:ab$'
    Check '-e evaluates C#'        @('-e', 'DateTime.Now.AddDays(1)') '\d'
    Check '-p property functions'  @('-p', '$([System.Guid]::NewGuid())') '^[0-9a-f-]{36}$'
    Check 'project /t and /p'      @('build.proj', '/t:Build', '/p:Cfg=Release') 'Building Release'
    Check '-r adds a reference'    @('-r:System.Windows.Forms.dll', '-e', 'typeof(System.Windows.Forms.Form).Name') '^Form$'
    Check 'REPL persists state'    @('-i') '42' 0 @('var x = 40;', 'int F() { return x + 2; }', 'F()', ':q')

    # ---------------------------------------------------------------- Scripts
    Section 'Scripts'
    Check 'README sample script (exit code is its result)' @('sample.csx') '(?s)16.*helper loaded.*True' 17
    Check 'statement output'       @('result.csx') '^17$'
    Check 'program with Main'      @('program.cs', 'x') 'main 1' 7
    Check 'globals Args V Print Expand Eval' @('globals.csx') '(?s)V=42.*1;2;3.*Expand=5.*Eval=10'
    Check 'default namespaces'     @('namespaces.csx') '^\.txtabTrue$'

    # --------------------------------------------------------------- Language
    Section 'Supported language features'
    if ($onWindows) { $r = Invoke-Tool $Exe @('language.csx') $null }
    else { $r = Invoke-Tool 'mono' @($Exe, 'language.csx') $null }
    $lines = $r.Text -split "`n"
    foreach ($line in $lines) {
        if ($line -match '^ok (.+?)\s*$') { Report $Matches[1] $true '' }
        elseif ($line.Trim()) { Report 'language.csx' $false $line }
    }
    Report 'language.csx ran to the end' ($r.Code -eq 0 -and $r.Text -match 'ok overflow wraps') "exit $($r.Code)`n$($r.Text)"

    Section 'Unsupported features are rejected (exit 2)'
    $unsupported = [ordered]@{
        'inheritance'       = 'class A {} class B : A {}'
        'interface'         = 'interface I {}'
        'struct'            = 'struct S {}'
        'delegate type'     = 'delegate void D();'
        'event declaration' = 'class A { public event EventHandler E; }'
        'operator overload' = 'class A { public static A operator +(A x, A y) { return x; } }'
        'indexer'           = 'class A { public int this[int i] { get { return i; } } }'
        'extension method'  = 'static class E { public static int Two(this int x) { return 2; } }'
        'yield'             = 'static IEnumerable<int> F() { yield return 1; }'
        'async await'       = 'async void F() { }'
        'linq query syntax' = 'var q = from x in new[] { 1 } select x;'
        'named argument'    = 'Math.Max(val1: 1, val2: 2);'
        'checked'           = 'checked { int a = 1; }'
        'goto'              = 'goto done;'
        'unsafe'            = 'unsafe { }'
        'conditional compilation' = "#if DEBUG`nPrint(1);`n#endif"
    }
    foreach ($name in $unsupported.Keys) {
        Write-Sample 'unsupported.csx' $unsupported[$name]
        Check $name @('unsupported.csx') 'error' 2
    }
    Remove-Item (Join-Path $work 'unsupported.csx')

    Section 'Exit codes and limits'
    Check 'success is 0'            @('-e', '1+1') '^2$' 0
    Check 'runtime error is 1'      @('boom.csx') 'boom' 1
    Check 'syntax error is 2'       @('syntax.csx') 'error' 2
    Check 'returned int'            @('ret.csx') '' 5
    Check 'recursion limit'         @('deep.csx') 'deeper than 2000' 1

    # ----------------------------------------------------- Property functions
    Section 'Property functions'
    Check '$(Name) from environment' @('-p', '$(PATH)') '.'
    Check '$(Name) missing is empty' @('-p', '[$(NoSuchName_123)]') '^\[\]$'
    Check 'DateTime.Now.ToString'    @('-p', '$([System.DateTime]::Now.ToString(''yyyy-MM-dd''))') '^\d{4}-\d\d-\d\d$'
    Check 'Math.Max'                 @('-p', '$([System.Math]::Max(1, 2))') '^2$'
    $env:CSI_DIR = $work
    Check 'Path.Combine'             @('-p', '$([System.IO.Path]::Combine(''$(CSI_DIR)'', ''a'', ''b.txt''))') 'a[\\/]b\.txt$'
    Check 'Split and index'          @('-p', '$(PATH.Split('';'')[0])') '.'
    if ($onWindows) {
        Check 'Registry:'            @('-p', '$(Registry:HKEY_CURRENT_USER\Environment@TEMP)') '.'
    } else { Skip 'Registry:' 'Windows only' }
    Check '[MSBuild]::Add'           @('-p', '$([MSBuild]::Add(2, 3))') '^5$'
    Check '[MSBuild]::Subtract'      @('-p', '$([MSBuild]::Subtract(9, 4))') '^5$'
    Check '[MSBuild]::Multiply'      @('-p', '$([MSBuild]::Multiply(6, 7))') '^42$'
    Check '[MSBuild]::Divide'        @('-p', '$([MSBuild]::Divide(20, 4))') '^5$'
    Check '[MSBuild]::Modulo'        @('-p', '$([MSBuild]::Modulo(9, 4))') '^1$'
    Check '[MSBuild]::BitwiseOr'     @('-p', '$([MSBuild]::BitwiseOr(4, 1))') '^5$'
    Check '[MSBuild]::BitwiseAnd'    @('-p', '$([MSBuild]::BitwiseAnd(6, 3))') '^2$'
    Check '[MSBuild]::ValueOrDefault' @('-p', '$([MSBuild]::ValueOrDefault(''$(NoSuchName_123)'', ''d''))') '^d$'
    Check '[MSBuild]::EnsureTrailingSlash' @('-p', '$([MSBuild]::EnsureTrailingSlash(''abc''))') '^abc[\\/]$'
    if ($onWindows) {
        Check '[MSBuild]::GetRegistryValue' @('-p', '$([MSBuild]::GetRegistryValue(''HKEY_CURRENT_USER\Environment'', ''TEMP''))') '.'
    } else { Skip '[MSBuild]::GetRegistryValue' 'Windows only' }
    Check '[MSBuild]::VersionEquals'      @('-p', '$([MSBuild]::VersionEquals(''1.2'', ''1.2''))') '^True$'
    Check '[MSBuild]::VersionGreaterThan' @('-p', '$([MSBuild]::VersionGreaterThan(''2.0'', ''1.9''))') '^True$'
    Check '[MSBuild]::VersionLessThan'    @('-p', '$([MSBuild]::VersionLessThan(''2.0'', ''1.9''))') '^False$'

    # ---------------------------------------------------------- Project files
    Section 'Project files'
    Check 'default target and dependencies' @('build.proj') '(?s)Configuration: Debug.*Building Debug.*post ran'
    Check 'single target'                   @('build.proj', '/t:Init') '^Configuration: Debug$'
    Check 'conditions'                      @('cond.proj') '^c1\nc2\nc3\nc4\nc5$'

    # ---------------------------------------------------------- XML with CDATA
    Section 'XML files with C# in CDATA'
    Check 'sections share classes and variables' @('example.xml') '^Hello, from XML\nsquares: 1, 4, 9, 16, 25$'
    Check '/p: values reach the code'            @('example.xml', '/p:Name=World') 'Hello, World'
    Check 'error reports the line in the XML'    @('broken.xml') 'broken\.xml\(3,\d+\): error' 2

    # ------------------------------------------------------------- Message box
    Section 'Message box (click OK)'
    if ($NoMessageBox) { Skip 'MessageBox' '-NoMessageBox' }
    elseif (-not $onWindows) { Skip 'MessageBox' 'Windows only' }
    elseif (-not [Environment]::UserInteractive) { Skip 'MessageBox' 'no interactive desktop' }
    else {
        Write-Host '  A message box is opening. Check the taskbar if you do not see it.'
        Check 'MessageBox.Show' @('-r:System.Windows.Forms.dll', 'msgbox.csx') 'MessageBox returned OK'
    }

    # ------------------------------------------------------------ No new files
    Section 'Files'
    $after = @(Get-ChildItem -Path $work -Recurse -File | ForEach-Object { $_.FullName })
    $new = @($after | Where-Object { $before -notcontains $_ })
    Report 'runs left no new files in the test folder' ($new.Count -eq 0) ($new -join "`n")

    # ---------------------------------------------------------------------- COM
    Section 'COM automation'
    $admin = $onWindows -and ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

    if (-not $onWindows) { Skip 'COM' 'Windows only' }
    elseif ($SkipCom) { Skip 'COM' '-SkipCom' }
    elseif ($admin) { Skip 'COM' 'elevated processes ignore per user registration; run from a normal prompt' }
    elseif (Test-Path 'Registry::HKEY_CLASSES_ROOT\CsInterp.Engine') { Skip 'COM' 'already registered; not touching it' }
    else {
        try {
            Check '--register' @('--register') 'Registered'

            # A child PowerShell, so that this one does not lock CsInterp.exe.
            Write-Sample 'com.ps1' @'
$ErrorActionPreference = 'Stop'
$cs = New-Object -ComObject CsInterp.Engine
"sqrt=" + $cs.Eval('Math.Sqrt(144)')
$cs.SetVariable('n', 21)
"run=" + $cs.Run('(int)V.n * 2')
"get=" + $cs.GetVariable('n')
$cs.SetProperty('Name', 'world')
"expand=" + $cs.Expand('hello $(Name)')
$null = $cs.Run('Console.WriteLine("captured");')
"output=" + $cs.Output.Trim()
"file=" + $cs.RunFile((Join-Path $PSScriptRoot 'ret.csx'), $null)
$cs.AddReference('System.Windows.Forms.dll')
"ref=" + $cs.Run('typeof(System.Windows.Forms.Form).Name')
'@
            $shell = Join-Path $PSHOME 'powershell.exe'
            if (-not (Test-Path $shell)) { $shell = Join-Path $PSHOME 'pwsh.exe' }
            $r = Invoke-Tool $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $work 'com.ps1')) $null
            foreach ($expected in 'sqrt=12', 'run=42', 'get=21', 'expand=hello world', 'output=captured', 'file=5', 'ref=Form') {
                Report "PowerShell $expected" ($r.Text -match "(?m)^$([regex]::Escape($expected))\s*$") $r.Text
            }

            if (Test-Path (Join-Path $env:WINDIR 'System32\vbscript.dll')) {
                Write-Sample 'test.vbs' @'
Set cs = CreateObject("CsInterp.Engine")
cs.SetVariable "n", 21
WScript.Echo "run=" & cs.Run("(int)V.n * 2")
WScript.Echo "year=" & cs.Eval("$([System.DateTime]::Now.Year)")
cs.Run "Console.WriteLine(""hello"");"
WScript.Echo "output=" & cs.Output
'@
                $r = Invoke-Tool 'cscript.exe' @('//nologo', (Join-Path $work 'test.vbs')) $null
                foreach ($expected in 'run=42', "year=$((Get-Date).Year)", 'output=hello') {
                    Report "VBScript $expected" ($r.Text -match "(?m)^$([regex]::Escape($expected))\s*$") $r.Text
                }
            } else { Skip 'VBScript' 'not installed' }
        }
        finally {
            Check '--unregister' @('--unregister') 'Unregistered'
            Report 'registration removed' (-not (Test-Path 'Registry::HKEY_CLASSES_ROOT\CsInterp.Engine')) 'CsInterp.Engine is still in the registry'
        }
    }
}
catch {
    Report 'test run' $false "$_"
}
finally {
    Pop-Location
    if ($KeepFiles) { Write-Host "`nTest files kept in $work" }
    else {
        Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $work) { Write-Host "`nCould not delete $work" -ForegroundColor Yellow }
    }
}

Write-Host "`n$script:pass passed, $script:fail failed, $script:skip skipped"
if ($script:fail -gt 0) { exit 1 }
exit 0
