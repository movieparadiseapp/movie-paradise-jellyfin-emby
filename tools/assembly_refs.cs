// Prints "<file>\t<referenced assembly>\t<version>" for each DLL given; tools/package.py runs it (dotnet run tools/assembly_refs.cs).
#:property RestorePackagesWithLockFile=false
using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
foreach (var path in args)
{
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    foreach (var h in md.AssemblyReferences)
    {
        var r = md.GetAssemblyReference(h);
        Console.WriteLine($"{Path.GetFileName(path)}\t{md.GetString(r.Name)}\t{r.Version}");
    }
}
