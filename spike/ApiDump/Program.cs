using System.Reflection;
using System.Runtime.InteropServices;

// usage: ApiDump <dir-with-dlls> <TypeFullName>...
var dir = args[0];
var paths = Directory.GetFiles(dir, "*.dll").Concat(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
foreach (var extra in Environment.GetEnvironmentVariable("APIDUMP_EXTRA")?.Split(':', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>())
    paths = paths.Concat(Directory.GetFiles(extra, "*.dll"));
using var ctx = new MetadataLoadContext(new PathAssemblyResolver(paths.GroupBy(Path.GetFileName).Select(g => g.First())));
var asms = Directory.GetFiles(dir, "*.dll").Select(p => { try { return ctx.LoadFromAssemblyPath(p); } catch { return null; } }).Where(a => a != null).ToList();
foreach (var name in args.Skip(1))
{
    var t = asms.Select(a => a!.GetType(name)).FirstOrDefault(x => x != null);
    if (t == null)
    {
        var hits = asms.SelectMany(a => { try { return a!.GetTypes(); } catch (ReflectionTypeLoadException e) { return e.Types.Where(x => x != null)!; } })
            .Where(x => x!.Name == name || x.FullName!.EndsWith("." + name)).Select(x => x!.FullName).ToList();
        Console.WriteLine($"== {name}: not found{(hits.Count > 0 ? "; candidates: " + string.Join(", ", hits) : "")}");
        continue;
    }
    Console.WriteLine($"== {t.FullName} : {t.BaseType?.FullName} [{string.Join(", ", t.GetInterfaces().Select(i => i.Name))}]");
    const BindingFlags F = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    try
    {
        foreach (var c in t.GetConstructors()) Console.WriteLine($"  ctor({string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})");
        foreach (var p in t.GetProperties(F)) Console.WriteLine($"  prop {p.PropertyType.Name} {p.Name}");
        foreach (var e in t.GetEvents(F)) Console.WriteLine($"  event {e.EventHandlerType?.ToString()} {e.Name}");
        foreach (var m in t.GetMethods(F).Where(m => !m.IsSpecialName)) Console.WriteLine($"  {m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})");
        if (t.IsEnum) Console.WriteLine("  values: " + string.Join(", ", t.GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => f.Name)));
    }
    catch (Exception e) { Console.WriteLine("  (members unreadable: " + e.Message + ")"); }
}
