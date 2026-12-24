// Builds the stock shader catalog the way a player's first Vulkan launch does: from the shipped manifests only,
// compiling every module from the installed game. Then checks the result against a locally packaged full catalog
// (if present) and runs the renderer's own catalog validation on it.
//   StockCatalogBuild <game-Content> <assets-root> <work-directory>
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using ClientPlugin.Rendering.Shaders;

if (args.Length != 3) throw new ArgumentException("StockCatalogBuild <game-Content> <assets-root> <work-directory>");
string content = Path.GetFullPath(args[0]), assets = Path.GetFullPath(args[1]), work = Path.GetFullPath(args[2]);
string shippedFull = Path.Combine(assets, "Shaders", "Vanilla");
string manifestsOnly = Path.Combine(work, "Shipped");
if (Directory.Exists(work)) Directory.Delete(work, true);
foreach (string relative in new[] { "catalog.xml.gz", "coverage.xml", "Extra/manifest.xml", "LightTiles/manifest.xml", "ObjectTint/manifest.xml" })
{
    string target = Path.Combine(manifestsOnly, "Shaders", "Vanilla", relative);
    Directory.CreateDirectory(Path.GetDirectoryName(target));
    File.Copy(Path.Combine(shippedFull, relative), target);
}
// A folder with an open file cannot be renamed; publishing waits out a brief hold and reports a lasting one.
{
    var publish = typeof(StockShaderCatalogBuilder).GetMethod("Publish", BindingFlags.NonPublic | BindingFlags.Static).CreateDelegate<Action<string, string>>();
    string from = Path.Combine(work, "HeldFrom"), to = Path.Combine(work, "HeldTo"), file = Path.Combine(from, "module.spv");
    Directory.CreateDirectory(from); File.WriteAllText(file, "module");
    bool Refused(Action move) { try { move(); return false; } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; } }
    var hold = File.OpenRead(file);
    if (!Refused(() => Directory.Move(from, to))) throw new Exception("The held folder was expected to refuse a plain rename.");
    if (!Refused(() => publish(from, to)) || !File.Exists(file)) throw new Exception("A lasting hold must be reported and keep the build.");
    var release = Task.Run(() => { Thread.Sleep(150); hold.Dispose(); });
    publish(from, to); release.Wait();
    if (!File.Exists(Path.Combine(to, "module.spv")) || Directory.Exists(from)) throw new Exception("The catalog was not published after a brief hold.");
    Console.WriteLine("Publishing survives a brief hold and reports a lasting one");
}
var timing = Stopwatch.StartNew();
string root = StockShaderCatalogBuilder.Ensure(manifestsOnly, content, Path.Combine(work, "UserData"), Console.WriteLine);
Console.WriteLine($"Built {root} in {timing.Elapsed.TotalSeconds:F0} s");
string built = Path.Combine(root, "Shaders", "Vanilla");
string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
int compared = 0, missing = 0, differing = 0;
if (Directory.Exists(Path.Combine(shippedFull, "Modules")))
    foreach (string folder in new[] { "Modules", "Extra", "LightTiles", "ObjectTint" })
    foreach (string local in Directory.EnumerateFiles(Path.Combine(built, folder), "*.spv"))
    {
        // A local packaged folder may also hold orphans from older contracts; compare what the build produced.
        string packaged = Path.Combine(shippedFull, folder, Path.GetFileName(local));
        compared++;
        if (!File.Exists(packaged)) { missing++; Console.WriteLine("not in the packaged catalog " + folder + "/" + Path.GetFileName(local)); }
        else if (Hash(local) != Hash(packaged)) { differing++; Console.WriteLine("differs " + folder + "/" + Path.GetFileName(local)); }
    }
Console.WriteLine($"Compared {compared} built modules with the packaged catalog: {missing} absent there, {differing} differing");
var validate = typeof(StockShaderCatalogBuilder).Assembly.GetType("ClientPlugin.Diagnostics.ShaderSuiteStatus", true)
    .GetMethod("ValidateCatalog", BindingFlags.NonPublic | BindingFlags.Static);
var library = (VulkanShaderLibrary)validate.Invoke(null, new object[] { content, root, (Action<string>)Console.WriteLine });
Console.WriteLine($"Renderer validation passed: {library.VariantCount} variants, {library.ModuleCount} modules");
timing.Restart();
StockShaderCatalogBuilder.Ensure(manifestsOnly, content, Path.Combine(work, "UserData"), Console.WriteLine);
Console.WriteLine($"Second launch reused the catalog in {timing.ElapsedMilliseconds} ms");
return missing + differing == 0 ? 0 : 1;
