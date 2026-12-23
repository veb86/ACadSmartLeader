using NanoCheck;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

var plugin = args[0];
var used = NanoCadApiStubs.FindHostApiReferences(plugin);
if (!used.Any(m => m.Contains("::ShowModalWindow(")) || !used.Any(m => m.Contains("MLeader::")))
    throw new InvalidOperationException("Expected nanoCAD WPF and MLeader calls.");

using var stream = File.OpenRead(plugin);
using var pe = new PEReader(stream);
var md = pe.GetMetadataReader();
var references = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name));
var resources = md.ManifestResources.Select(h => md.GetString(md.GetManifestResource(h).Name));
if (references.Any(n => n.ToLowerInvariant() is "acmgd" or "acdbmgd" or "accoremgd") ||
    !resources.Any(n => n.StartsWith("Embedded.NCalc", StringComparison.Ordinal)) ||
    resources.Any(n => n.StartsWith("Embedded.Host", StringComparison.OrdinalIgnoreCase)))
    throw new InvalidOperationException("Unexpected CAD dependency.");

foreach (var version in new[] { 24, 25, 26 })
{
    var dir = Path.Combine(args[1], $"modplus.nanocad.api.{version}", "2.0.0", "lib", "net6.0");
    var defined = NanoCadApiStubs.FindDefinedMembers(dir);
    var stubs = NanoCadApiStubs.FindStubs(dir);
    var invalid = used.Except(defined).Concat(used.Intersect(stubs)).ToArray();
    if (invalid.Length > 0)
        throw new InvalidOperationException($"nanoCAD {version} missing or stubbed methods: " + string.Join(", ", invalid));
    Console.WriteLine($"nanoCAD {version}: checked {used.Count} host methods.");
}
