using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

if (!File.Exists("Acp.slnx"))
{
    Console.Error.WriteLine("Run from the SDK repository root.");
    return 1;
}

string? output = null;
if (args is ["--output", var path] && !string.IsNullOrWhiteSpace(path) && !Path.Exists(path))
    output = Path.GetFullPath(path);
else if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: VerifyPackages [--output <new-directory>]. The output path must not already exist.");
    return 1;
}

var prerequisites = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
var config = Path.GetFullPath("tools/VerifyPackages/offline.config");
var scratch = Directory.CreateTempSubdirectory("acp-verify-");
try
{
    var feed = scratch.CreateSubdirectory("feed").FullName;
    var consumer = scratch.CreateSubdirectory("consumer").FullName;
    var cache = Path.Combine(scratch.FullName, "packages");
    var version = Dotnet(["msbuild", "src/Acp.Kiro/Acp.Kiro.csproj", "-p:Configuration=Release", "-getProperty:PackageVersion"]).Trim();
    Console.WriteLine($"Verifying local SDK packages {version}");
    var project = CreateConsumer(consumer, version);

    // Even a warm prerequisites folder containing this exact version must not satisfy restore.
    var failure = Dotnet(["restore", project, "--configfile", config], expectFailure: true);
    if (!failure.Split('\n').Any(line => line.Contains("NU1101") && line.Contains("RhymeLabs.Acp.Kiro")))
        throw new InvalidOperationException($"Expected missing RhymeLabs.Acp.Kiro in the empty feed.\n{failure}");
    Console.WriteLine("Empty feed: restore rejected RhymeLabs.Acp.Kiro (NU1101).");

    Console.Write(Dotnet(["pack", "Acp.slnx", "-c", "Release", "--artifacts-path", Path.Combine(scratch.FullName, "build"),
        "-o", feed, $"-p:RestoreConfigFile={config}", "--disable-build-servers"]));
    Console.Write(Dotnet(["build", project, "-c", "Release", $"-p:RestoreConfigFile={config}", "--disable-build-servers"]));
    var packages = CheckRestore(consumer, cache, feed, version);
    var suite = Directory.GetFiles(Path.Combine(consumer, "bin", "Release"), "Consumer.dll", SearchOption.AllDirectories).Single();
    Console.Write(Dotnet([suite, "--results-directory", Path.GetFullPath("TestResults")], workingDirectory: consumer));

    // Export only the files restored by the consumer, never a second pack or a feed glob.
    if (output is not null)
    {
        Directory.CreateDirectory(output);
        foreach (var (source, hash) in packages)
        {
            var target = Path.Combine(output, Path.GetFileName(source));
            File.Copy(source, target);
            using var copy = File.OpenRead(target);
            if (!SHA512.HashData(copy).SequenceEqual(hash))
                throw new InvalidDataException($"Exported package differs from the tested package: {target}");
        }
    }
    return 0;

    string Dotnet(string[] arguments, bool expectFailure = false, string? workingDirectory = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        foreach (var name in new[] { "KIRO_LIVE_COORDINATION", "KiroPackageVersion", "NUGET_FALLBACK_PACKAGES",
            "RestoreSources", "RestoreAdditionalProjectSources", "RestoreFallbackFolders", "RestorePackagesPath" })
            start.Environment.Remove(name);
        start.Environment["NUGET_PACKAGES"] = cache;
        start.Environment["NuGetAudit"] = "false";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1";
        start.Environment["ACP_VERIFY_FEED"] = feed;
        start.Environment["ACP_VERIFY_PREREQUISITES"] = prerequisites;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet.");
        var stdout = child.StandardOutput.ReadToEnd();
        child.WaitForExit();
        if ((child.ExitCode != 0) != expectFailure)
            throw new InvalidOperationException($"Unexpected exit {child.ExitCode} from dotnet {arguments[0]}.\n{stdout}");
        return stdout;
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally { scratch.Delete(recursive: true); }

static string CreateConsumer(string directory, string version)
{
    // Keep the test project's TUnit version and JSON settings, but require both lower layers transitively.
    File.Copy("Directory.Build.props", Path.Combine(directory, "Directory.Build.props"));
    File.Copy("tools/VerifyPackages/PackageTests.cs.in", Path.Combine(directory, "PackageTests.cs"));
    var project = XDocument.Load("tests/Acp.Tests/Acp.Tests.csproj");
    project.Descendants("ProjectReference").Remove();
    project.Root!.Add(new XElement("ItemGroup",
        new XElement("PackageReference", new XAttribute("Include", "RhymeLabs.Acp.Kiro"), new XAttribute("Version", $"[{version}]")),
        new XElement("Compile", new XAttribute("Include", Path.GetFullPath("tests/Acp.Tests/*.cs"))),
        new XElement("Compile", new XAttribute("Include", Path.GetFullPath("tests/Kiro.Coordination.Tests/*.cs")),
            new XAttribute("Exclude", Path.GetFullPath("tests/Kiro.Coordination.Tests/Live*.cs")))));
    var path = Path.Combine(directory, "Consumer.csproj");
    project.Save(path);
    return path;
}

static Dictionary<string, byte[]> CheckRestore(string consumer, string cache, string feed, string version)
{
    var assets = JsonElement.Parse(File.ReadAllText(Path.Combine(consumer, "obj", "project.assets.json")));
    var folder = assets.GetProperty("packageFolders").EnumerateObject().Single().Name;
    if (Path.TrimEndingDirectorySeparator(folder) != cache)
        throw new InvalidDataException("Consumer used a package cache outside the verification directory.");
    var libraries = assets.GetProperty("libraries");
    if (libraries.EnumerateObject().Any(entry => entry.Value.GetProperty("type").GetString() == "project"))
        throw new InvalidDataException("Consumer resolved a project reference.");
    var packages = new Dictionary<string, byte[]>();
    foreach (var id in new[] { "RhymeLabs.Acp.Protocol", "RhymeLabs.Acp", "RhymeLabs.Acp.Kiro" })
    {
        var library = libraries.GetProperty($"{id}/{version}");
        using var package = File.OpenRead(Path.Combine(feed, $"{id}.{version}.nupkg"));
        var hash = SHA512.HashData(package);
        if (library.GetProperty("type").GetString() != "package" ||
            library.GetProperty("sha512").GetString() != Convert.ToBase64String(hash))
            throw new InvalidDataException($"Consumer did not restore the freshly packed {id}.");
        packages.Add(package.Name, hash);
        Console.WriteLine($"{id} {version}: restored package SHA-512 matches.");
    }
    return packages;
}
