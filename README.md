# CsInterp

A single file C# script interpreter for Windows using only what ships with .NET Framework 4.8. No SDK, NuGet or Roslyn.

It runs MSBuild style property functions, C# scripts, simple programs, small project files and a REPL, and it registers a COM object so VBScript, JScript, VBA and PowerShell can do the same.

## Files and processes

- **CsInterp creates no files and no temporary files, and starts no processes.** Scripts are parsed and run inside the current process.
- A script can still do either: `File.WriteAllText`, `Process.Start`, or a .NET feature that does it internally, such as `XmlSerializer` or CodeDom. CsInterp does not track or clean up what your script creates.
- `--register` writes registry keys, only when you ask. `--unregister` removes them.
- Windows and the CLR may keep their own logs or caches for any .NET program.

> **Security:** there is no sandbox. Scripts, `$(...)` expressions and project files run with your full user rights. While the COM object is registered, any process that can create it can run arbitrary C#. Only run trusted input, never pass it text from the network or another user, and unregister it when you do not need it.

## Build

```bat
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
%CSC% /nologo /out:CsInterp.exe CsInterp.cs
```

Optional DLL from the same source:

```bat
%CSC% /nologo /target:library /out:CsInterp.dll CsInterp.cs
```

## Command line

| Command | Action |
|---|---|
| `CsInterp script.csx a b` | Run a script or program |
| `CsInterp -e "DateTime.Now.AddDays(1)"` | Evaluate C# and print the result |
| `CsInterp -p "$([System.Guid]::NewGuid())"` | Expand property functions |
| `CsInterp build.proj /t:Build /p:Cfg=Release` | Run a project file |
| `CsInterp -i` | REPL (`:q` quits) |
| `CsInterp -r:System.Windows.Forms.dll script.csx` | Add a reference |
| `CsInterp --register` / `--unregister` | COM registration, current user |
| add `--machine` | All users (elevated prompt) |

Exit codes: `0` success, `1` runtime error, `2` syntax or unsupported feature error. An `int` returned by a script or `Main` becomes the exit code.

In PowerShell and `cmd` scripts, quote with care: PowerShell expands `$(...)` inside double quotes, so use single quotes there.

## Scripts

```csharp
#r "System.Windows.Forms.dll"
#load "helpers.csx"
using System.Globalization;

int Square(int n) { return n * n; }      // top level method
class Point { public int X; }            // top level type

var p = new Point { X = Square(4) };
Print(p.X);
Print(Expand("$([System.Environment]::MachineName)"));
p.X + 1                                  // no semicolon: this is the result
```

A script with no top level statements and a `static Main` runs as a program.

| Global | Meaning |
|---|---|
| `Args` | Script arguments |
| `Print(obj)` | Write a line; sequences join with `;` |
| `Expand(text)` / `Eval(text)` | Property functions, as string or typed object |
| `V` | Variable bag shared with the host |

Default namespaces: `System`, `System.IO`, `System.Linq`, `System.Text`, `System.Collections.Generic`, `System.Text.RegularExpressions`.

## Language support

This is an **interpreter for a subset of C# 5**, not the C# compiler.

**Supported:** variables and `var`, operators and numeric promotion, `if`, `for`, `foreach`, `while`, `do`, `switch`, `try`/`catch`/`finally`, `throw`, `using`, `lock`, lambdas and closures, .NET objects, generics, arrays, initializers, anonymous objects, LINQ method syntax, events, `ref`/`out`, `params`, optional parameters, enums, classes with fields, properties, constructors and static or instance methods, top level methods and properties.

**Not supported** (most are reported as errors before anything runs): inheritance, interfaces, `struct`, `delegate` and `event` declarations, operator overloads, indexers in script classes, extension method declarations, iterators (`yield`), `async`/`await`, LINQ query syntax, named arguments, `checked`, `goto`, `unsafe`, conditional compilation.

**Behaves differently from compiled C#:**

- **Types are checked when code runs.** A misspelled name or wrong type in a branch that never runs goes unnoticed.
- Overloads are chosen from the runtime types of the values.
- A generic result that depends on a lambda is `object`. For example `Select` produces `IEnumerable<object>`, which is converted when a typed list or array is needed.
- Script classes are not real CLR types, so .NET code that reflects over them (serializers, data binding) will not see their members. `typeof` and `List<YourClass>` see a generic script object type.
- .NET value types are held boxed. Copying a mutable struct shares it instead of copying it.
- Integer arithmetic always wraps on overflow.
- Script recursion is limited: 2000 calls on the command line, 200 by default under COM.
- It is much slower than compiled code. A simple loop runs in the order of a million iterations per second on a test machine.

In the REPL, variables, methods and classes all persist between lines.

## Property functions

```text
$(Name)                                   property, else environment variable, else empty
$([System.DateTime]::Now.ToString('yyyy-MM-dd'))
$([System.Math]::Max(1, 2))
$([System.IO.Path]::Combine('$(TEMP)', 'a', 'b.txt'))
$(PATH.Split(';')[0])
$(Registry:HKEY_CURRENT_USER\Environment@TEMP)
$([MSBuild]::Add(2, 3))
```

`[MSBuild]` intrinsics: `Add`, `Subtract`, `Multiply`, `Divide`, `Modulo`, `BitwiseOr`, `BitwiseAnd`, `ValueOrDefault`, `EnsureTrailingSlash`, `GetRegistryValue`, `VersionEquals`, `VersionGreaterThan`, `VersionLessThan`.

This is a subset of MSBuild, and unlike MSBuild it does not restrict which types you can call. A type must live in an assembly that is already loaded, or be written with its assembly qualified name. Generic methods and `out`/`ref` parameters are not supported.

## Project files

```xml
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
```

Conditions support `== != < > <= >=`, `and`, `or`, `!`, parentheses and `Exists()`. `ItemGroup`, imports and real MSBuild tasks are not implemented.

## C# in an XML file

For code only, put `<Script>` elements directly under any root element. No `<Project>` or `<Target>` is needed.

```xml
<Scripts>
  <Script><![CDATA[
    var limit = 3;
  ]]></Script>
  <Script><![CDATA[
    for (int i = 0; i < limit; i++) Print(i);
  ]]></Script>
</Scripts>
```

```bat
CsInterp.exe example.xml /p:Name=World
```

- The file extension must be `.xml`, `.proj` or `.targets`.
- Sections run in order and share variables, methods and classes. `<Script>` elements inside a `<Target>` do not share them (use `V` there).
- `<PropertyGroup>`, `Condition` and `<Script File="x.csx" />` also work. Root scripts run before any targets.
- The code is not `$(...)` expanded. Use `Expand("$(Name)")`.
- CDATA ends at the first `]]>`. If your code needs that sequence, as in `a[b[0]]>1`, add a space: `a[b[0]] > 1`.

## COM automation

```bat
CsInterp.exe --register
```

VBScript (`cscript test.vbs`):

```vbscript
Set cs = CreateObject("CsInterp.Engine")
cs.SetVariable "n", 21
WScript.Echo cs.Run("(int)V.n * 2")
WScript.Echo cs.Eval("$([System.DateTime]::Now.Year)")
cs.Run "Console.WriteLine(""hello"");"
WScript.Echo cs.Output
```

PowerShell:

```powershell
$cs = New-Object -ComObject CsInterp.Engine
$cs.Eval('Math.Sqrt(144)')
```

| Member | Purpose |
|---|---|
| `Eval(expr)` | Text starting with `$(` is a property expression, anything else is C# |
| `Run(code)` / `RunFile(path, args)` | Run a script |
| `Expand(text)` | Expand `$(...)` in a string |
| `SetVariable` / `GetVariable` | Exchange values with `V` |
| `SetProperty` | Define a `$(Name)` property |
| `AddReference(path)` | Add a `#r` reference |
| `Output` | Console text from the last `Eval`, `Run` or `RunFile` |

Registration stores the full path of the file, so register again after moving it.

---

# .NET internals

## Two execution paths

```text
$(...) text  ->  small parser  ->  reflection  ->  object

script text  ->  Lexer  ->  Parser  ->  tree of Expr/Stmt nodes  ->  evaluated in process
```

## Why there is no compiler

.NET Framework 4.8 has no supported in-process C# compiler API. `CSharpCodeProvider` (CodeDom), even with `GenerateInMemory`, writes temporary files and starts `csc.exe`. Roslyn is a separate package. The only way to meet "no files, no child process" with in-box parts is to interpret the code, which is why the language is a subset.

## The interpreter

- **Lexer** turns text into tokens with file, line and column. `#r` and `#load` are handled here.
- **Parser** is recursive descent. It resolves the classic C# ambiguities by looking ahead: cast or parentheses, generic call or less-than, declaration or expression.
- **Tree walking:** each node has `Eval` or `Exec`. `break`, `continue` and `return` are returned as signals, not thrown.
- **Scopes** form a chain. A closure keeps a reference to its scope, which is what makes captured variables work.
- **Errors** keep their real .NET type, so `catch` works normally. The script location travels in `Exception.Data`.

## Reflection binding

For every .NET call the interpreter does at run time what `csc` would do at compile time: find members by name, try each overload, score the argument conversions, infer generic arguments, then `MethodBase.Invoke` the cheapest. Extension methods are found by scanning static classes in `System.Core` and referenced assemblies. These rules approximate the C# specification.

Reflection cannot call methods that take pointers or `Span<T>`, so those overloads are skipped.

## Delegates, IL and JIT

When .NET needs a real delegate (a LINQ predicate, a thread start, an event), the interpreter builds a thunk with `System.Linq.Expressions` and calls `Compile()`. That emits IL into a dynamic method in memory, which the JIT compiles to native code on first call. The thunk calls back into the tree. No assembly is saved.

## Memory and assemblies

- Parsed trees and variables are ordinary objects, so the garbage collector frees them. Running many different scripts does not pile up unloadable assemblies.
- `#r` loads an assembly with `Assembly.LoadFrom` or by name from the GAC. A loaded assembly stays until the process exits, and its file stays locked.

## COM interop

```text
client (cscript, Excel)
  -> CoCreateInstance(CLSID)
  -> registry: InprocServer32 = mscoree.dll
  -> mscoree starts CLR v4, loads CodeBase, creates CsInterp.ComEngine
  -> client receives a COM Callable Wrapper (CCW) around the managed object
```

| Attribute | Why |
|---|---|
| `[assembly: ComVisible(false)]` | Nothing is exposed by accident |
| `[Guid]` | Stable CLSID and IID |
| `[ProgId]` | The friendly name for `CreateObject` |
| `ClassInterfaceType.None` | No auto generated class interface, which breaks clients when the class changes |
| `InterfaceIsDual` | vtable calls and `IDispatch` late binding |
| `[DispId]` | Fixed member numbers for late bound callers |

Registry keys written (under `HKCU` or `HKLM`, `Software\Classes`):

```text
CsInterp.Engine\CLSID                  = {E5F2D9A4-8B13-4C6A-B0E5-93C7F1A2D8B6}
CLSID\{...}\ProgId                     = CsInterp.Engine
CLSID\{...}\InprocServer32             = mscoree.dll, ThreadingModel=Both
    Class, Assembly, RuntimeVersion, CodeBase (also under \1.0.0.0)
```

**Bitness.** A 32 bit client on 64 bit Windows reads the `Wow6432Node` view, so both views are written. The exe is AnyCPU and loads into either.

**Elevation.** Elevated processes ignore per-user COM registrations. Use `--machine` for them, and then keep the file in a folder that only administrators can write to, such as under `Program Files`. Otherwise a normal user could replace code that elevated processes load.

**Alternative.** `regasm /codebase CsInterp.dll` (elevated) writes the machine wide entries. It warns that the assembly is unsigned.

**Marshaling.** Values cross as `VARIANT`. `long` becomes `double` because VBScript has no 64 bit integer (large values lose precision). Arrays become `Variant()`. Enums, `Guid`, `TimeSpan`, `Version` and `char` become strings. Managed exceptions become an `HRESULT` plus error description, visible as `Err.Description`.

**Threading and console.** `Console.Out` is process wide, so COM calls are serialized while output is captured. Scripts run on the caller's thread and have no timeout: an endless loop blocks the host. The command line runs scripts on an STA thread with a 64 MB stack.

## Verification status

The source was compiled with Mono's `mcs -langversion:5` on Linux. Language features, property functions, a project file, the REPL and the `ComEngine` class (called directly from .NET) were exercised. A system call trace showed no child process. The only files touched were created and removed by the Mono runtime itself.

It has **not** been compiled with the Windows `csc.exe`, run on the Windows CLR, traced with a Windows tool, or activated through real COM. To check file and process activity on Windows, run a script under Sysinternals Process Monitor.
