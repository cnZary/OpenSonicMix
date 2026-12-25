using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("SonicCube.Protocol.Tests")]
// Without this, a winmm.dll in the program's own folder would be used instead of the one that belongs to Windows.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
