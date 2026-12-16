using System.Diagnostics;
using System.Text.RegularExpressions;
using CUE4Parse;
using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Sounds;
using CUE4Parse_Conversion.Textures;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using Serilog.Events;

namespace FModel.Cli;

// Headless, native-Linux front end for CUE4Parse (the library FModel is built on).
//   fmcli <game> info
//   fmcli <game> ls [glob] [--limit N]
//   fmcli <game> json <glob> [-o dir]          (stdout when one asset and no -o)
//   fmcli <game> export <glob> [-o dir] [--mesh gltf|psk|ueformat|usd] [--tex png|tga|jpeg|webp] [--no-json] [--props]
//   reader flags: --no-shadermaps (GUI's Read Shader Maps is on by default), --script (Read Script Data)
//     --props: FModel "Save Properties" JSON for every package, and follow references from it
//              (particle systems -> materials/static meshes, materials -> parents/textures)
//   fmcli <game> raw <glob> [-o dir]           (uasset/uexp/ubulk bytes as stored)
//   fmcli <game> loc <regex> [--lang en]       (localized strings: namespace, key, text)
//   fmcli <game> audio <cue sheet glob> [-o dir] [--hca-key 0x..]  (CRI ADX2 -> WAV + <sheet>.manifest.json)
// <game> is a key in games.json, or "custom" with --dir/--aes/--ver.
public static class Program
{
    private static readonly Dictionary<string, string?> Opts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> Args = [];
    private static string? GameDir;

    public static async Task<int> Main(string[] argv)
    {
        ParseArgs(argv);
        if (Args.Count < 2)
        {
            Console.Error.WriteLine("usage: fmcli <game> <info|ls|json|export|raw> [glob] [-o dir] [--mesh fmt] [--tex fmt] [--ver GAME_x] [--usmap file] [--dir paks] [--aes key] [-v]");
            return 1;
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(Opts.ContainsKey("v") ? LogEventLevel.Debug : LogEventLevel.Warning)
            .WriteTo.Console(standardErrorFromLevel: LogEventLevel.Verbose, outputTemplate: "[{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
        CUE4ParseLog.UseLogger(Log.Logger);

        var sw = Stopwatch.StartNew();
        var provider = await Mount(Args[0]);
        Console.Error.WriteLine($"mounted {provider.MountedVfs.Count} archives, {provider.Files.Count} files in {sw.ElapsedMilliseconds} ms");

        var glob = Args.Count > 2 ? Args[2] : "**";
        var outDir = Opts.GetValueOrDefault("o") ?? Path.Combine(Environment.CurrentDirectory, "Exports", Args[0]);
        return Args[1].ToLowerInvariant() switch
        {
            "info" => Info(provider),
            "ls" => Ls(provider, glob),
            "json" => Json(provider, glob, Opts.ContainsKey("o") ? outDir : null),
            "export" => await Export(provider, glob, outDir),
            "raw" => Raw(provider, glob, outDir),
            "loc" => Loc(provider, glob),
            "audio" => Audio.Export(provider, Match(provider, glob, true), outDir, GameDir!,
                Convert.ToUInt64(Opts.GetValueOrDefault("hca-key") ?? "0", 16)),
            _ => Fail($"unknown command '{Args[1]}'")
        };
    }

    private static void ParseArgs(string[] argv)
    {
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a.StartsWith('-') && a.Length > 1)
            {
                var key = a.TrimStart('-');
                var isFlag = key is "v" or "no-json" or "props" or "no-shadermaps" or "script";
                Opts[key] = isFlag || i + 1 >= argv.Length ? null : argv[++i];
            }
            else Args.Add(a);
        }
    }

    private static int Fail(string msg)
    {
        Console.Error.WriteLine(msg);
        return 1;
    }

    private static async Task<DefaultFileProvider> Mount(string game)
    {
        var cfgPath = Path.Combine(AppContext.BaseDirectory, "games.json");
        var cfg = File.Exists(cfgPath) ? JObject.Parse(File.ReadAllText(cfgPath))[game] as JObject : null;
        if (cfg is null && game != "custom") throw new ArgumentException($"game '{game}' not in {cfgPath}");

        string? Get(string key) => Opts.GetValueOrDefault(key) ?? cfg?[key]?.Value<string>();
        var dir = Get("dir") ?? throw new ArgumentException("--dir required");
        GameDir = dir;
        var version = Enum.Parse<EGame>(Get("ver") ?? Get("version") ?? "GAME_UE5_LATEST", true);

        var provider = new DefaultFileProvider(dir, SearchOption.AllDirectories, true, new VersionContainer(version));
        if (Get("usmap") is { } usmap) provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmap);
        // Same reader settings as the user's FModel GUI, so property JSON matches its "Save Properties" output.
        provider.ReadShaderMaps = !Opts.ContainsKey("no-shadermaps");
        provider.ReadScriptData = Opts.ContainsKey("script");
        provider.ReadNaniteData = true;
        PropertyUtil.SearchPropertyInTemplate = true;

        await OodleHelper.InitializeAsync();
        await ZlibHelper.InitializeAsync(Path.Combine(AppContext.BaseDirectory, ZlibHelper.DllName));

        provider.Initialize();
        if (Get("aes") is { } aes)
        {
            // One key per game: offer it for the default guid and for every guid the archives ask for.
            var key = new FAesKey(aes);
            var keys = new Dictionary<FGuid, FAesKey> { [new FGuid()] = key };
            foreach (var guid in provider.RequiredKeys) keys[guid] = key;
            await provider.SubmitKeysAsync(keys);
        }
        provider.PostMount();
        provider.LoadVirtualPaths();
        var lang = Opts.GetValueOrDefault("lang") ?? "en";
        provider.ChangeCulture(lang);
        if (provider.Internationalization.Count == 0 && !lang.Contains('-')) provider.ChangeCulture(lang + "-US"); // All's Justice ships en-US
        return provider;
    }

    private static Regex GlobToRegex(string glob)
    {
        // No wildcard: match the path itself, with or without extension, or anything under it.
        if (glob.IndexOfAny(['*', '?']) < 0)
        {
            var p = Regex.Escape(glob.TrimEnd('/'));
            return new Regex($"^{p}(\\.[^/]+)?$|^{p}/", RegexOptions.IgnoreCase);
        }
        var rx = Regex.Escape(glob).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]").Replace("\u0001", ".*");
        return new Regex($"^{rx}$", RegexOptions.IgnoreCase);
    }

    private static IEnumerable<GameFile> Match(DefaultFileProvider provider, string glob, bool packagesOnly)
    {
        var rx = GlobToRegex(glob);
        // Files.Values lists a path once per archive that carries it (vanilla plus every mod copy); keep only the
        // copy the game loads, so exports don't write one path several times: highest read order (_N_P patch
        // number), and on a tie the first archive by name (as the game mounts them; CUE4Parse's own lookup keeps
        // the last one)
        return provider.Files.Values
            .Where(f => (!packagesOnly || f.IsUePackage) && rx.IsMatch(f.Path))
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(Winner)
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase);
    }

    private static GameFile Winner(IGrouping<string, GameFile> copies)
    {
        if (copies.Skip(1).Any() && copies.All(f => f is VfsEntry))
            return copies.Cast<VfsEntry>()
                .OrderByDescending(f => f.Vfs.ReadOrder)
                .ThenBy(f => f.Vfs.Name, StringComparer.OrdinalIgnoreCase)
                .First();
        return copies.First();
    }

    private static int Info(DefaultFileProvider provider)
    {
        Console.WriteLine($"project:   {provider.ProjectName}");
        Console.WriteLine($"version:   {provider.Versions.Game} (ue {provider.Versions.Ver})");
        Console.WriteLine($"mappings:  {(provider.MappingsForGame is null ? "none" : "loaded")}");
        Console.WriteLine($"mounted:   {provider.MountedVfs.Count}  unloaded: {provider.UnloadedVfs.Count}");
        foreach (var vfs in provider.MountedVfs) Console.WriteLine($"  + {vfs.Name} ({vfs.FileCount} files, encrypted index: {vfs.IsEncrypted})");
        foreach (var vfs in provider.UnloadedVfs) Console.WriteLine($"  - {vfs.Name} (guid {vfs.EncryptionKeyGuid})");
        Console.WriteLine($"files:     {provider.Files.Count}");
        foreach (var g in provider.Files.Values.GroupBy(f => f.Extension.ToLowerInvariant()).OrderByDescending(g => g.Count()).Take(15))
            Console.WriteLine($"  .{g.Key,-12} {g.Count()}");
        return 0;
    }

    private static int Ls(DefaultFileProvider provider, string glob)
    {
        var limit = int.Parse(Opts.GetValueOrDefault("limit") ?? "0");
        var files = Match(provider, glob, false);
        if (limit > 0) files = files.Take(limit);
        foreach (var f in files) Console.WriteLine(f.Path);
        return 0;
    }

    private static int Json(DefaultFileProvider provider, string glob, string? outDir)
    {
        var files = Match(provider, glob, true).ToList();
        if (files.Count == 0) return Fail($"no packages match '{glob}'");
        if (outDir is null && files.Count == 1)
        {
            Console.WriteLine(JsonConvert.SerializeObject(provider.LoadPackage(files[0]).GetExports(), Formatting.Indented));
            return 0;
        }

        outDir ??= Path.Combine(Environment.CurrentDirectory, "Exports", Args[0]);
        var failed = 0;
        Parallel.ForEach(files, f =>
        {
            try { WriteJson(provider, f, outDir); }
            catch (Exception e) { Interlocked.Increment(ref failed); Log.Error("{Path}: {Err}", f.Path, e.Message); }
        });
        Console.Error.WriteLine($"wrote {files.Count - failed} json files to {outDir} ({failed} failed)");
        return failed == 0 ? 0 : 2;
    }

    private static string WriteJson(DefaultFileProvider provider, GameFile f, string outDir)
    {
        var path = Path.Combine(outDir, f.PathWithoutExtension + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonConvert.SerializeObject(provider.LoadPackage(f).GetExports(), Formatting.Indented));
        return path;
    }

    // Asset references as they appear in property JSON: "ObjectName": "Class'Name'", "ObjectPath": "/Game/Dir/Name.0"
    private static readonly Regex RefRx = new("\"ObjectName\":\\s*\"(\\w+)'[^']*'\",\\s*\"ObjectPath\":\\s*\"([^\"]+)\"", RegexOptions.Compiled);

    private static IEnumerable<GameFile> FollowedReferences(DefaultFileProvider provider, string json)
    {
        foreach (Match m in RefRx.Matches(json))
        {
            var cls = m.Groups[1].Value;
            if (!(cls.Contains("Texture") || cls is "Material" or "MaterialInstanceConstant" or "StaticMesh")) continue;
            var path = m.Groups[2].Value;
            if (path.StartsWith("/Script/")) continue;
            var dot = path.LastIndexOf('.');
            if (dot > path.LastIndexOf('/')) path = path[..dot];
            if (provider.TryGetGameFile(provider.FixPath(path), out var file)) yield return file;
        }
    }

    private static int Loc(DefaultFileProvider provider, string pattern)
    {
        var rx = new Regex(pattern == "**" ? "." : pattern, RegexOptions.IgnoreCase);
        foreach (var (ns, entries) in provider.Internationalization)
            foreach (var (key, text) in entries)
                if (rx.IsMatch(key) || rx.IsMatch(text) || rx.IsMatch(ns))
                    Console.WriteLine($"{ns}\t{key}\t{text.ReplaceLineEndings(" ")}");
        return 0;
    }

    private static int Raw(DefaultFileProvider provider, string glob, string outDir)
    {
        var count = 0;
        foreach (var f in Match(provider, glob, false))
        {
            if (f.IsUePackage && provider.TrySavePackage(f, out var parts))
            {
                foreach (var (name, data) in parts) WriteFile(Path.Combine(outDir, name), data);
            }
            else if (provider.TrySaveAsset(f, out var data)) WriteFile(Path.Combine(outDir, f.Path), data);
            else { Log.Error("{Path}: could not read", f.Path); continue; }
            count++;
        }
        Console.Error.WriteLine($"saved {count} files to {outDir}");
        return 0;
    }

    private static void WriteFile(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    private static async Task<int> Export(DefaultFileProvider provider, string glob, string outDir)
    {
        var mesh = (Opts.GetValueOrDefault("mesh") ?? "gltf").ToLowerInvariant() switch
        {
            "psk" or "actorx" => EMeshFormat.ActorX,
            "ueformat" or "uemodel" => EMeshFormat.UEFormat,
            "usd" => EMeshFormat.USD,
            _ => EMeshFormat.Gltf2
        };
        var tex = Enum.Parse<ETextureFormat>(Opts.GetValueOrDefault("tex") ?? "Png", true);
        // With --props, materials are written as property JSON (not CUE4Parse's material export) so they keep CachedExpressionData.
        var props = Opts.ContainsKey("props");
        var options = new ExportOptions(meshFormat: mesh, textureFormat: tex, exportMaterials: !props);
        // glTF can't hold animations in CUE4Parse, so those go out as psa instead.
        var animOptions = mesh == EMeshFormat.Gltf2 ? new ExportOptions(meshFormat: EMeshFormat.ActorX, textureFormat: tex, exportMaterials: !props) : options;
        var writeJson = !Opts.ContainsKey("no-json");

        var session = new ExportSession { MaxDegreeOfParallelism = Environment.ProcessorCount };
        var animSession = new ExportSession { MaxDegreeOfParallelism = Environment.ProcessorCount };
        int sounds = 0, jsons = 0, raws = 0, failed = 0, followed = 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<GameFile>(Match(provider, glob, false).Where(f => seen.Add(f.Path)));
        while (queue.TryDequeue(out var f))
        {
            if (f.IsUePackagePayload) continue; // .uexp/.ubulk travel with their .uasset
            if (!f.IsUePackage)
            {
                // Loose files (wem, bnk, ini, bik, ...) are already in their final format.
                if (provider.TrySaveAsset(f, out var bytes)) { WriteFile(Path.Combine(outDir, f.Path), bytes); raws++; }
                continue;
            }

            try
            {
                var queued = false;
                var exports = provider.LoadPackage(f).GetExports().ToList();
                foreach (var export in exports)
                {
                    if (export is USoundWave or UAkMediaAssetData)
                    {
                        export.Decode(true, out var fmt, out var data);
                        if (data is null) continue;
                        WriteFile(Path.Combine(outDir, $"{f.PathWithoutExtension}.{fmt.ToLowerInvariant()}"), data);
                        sounds++;
                        queued = true;
                        continue;
                    }
                    if (props && export is UMaterialInterface) continue;
                    if (export is UWorld && mesh != EMeshFormat.USD) continue; // CUE4Parse only writes maps as USD
                    try { (export is UAnimationAsset ? animSession : session).Add(export); queued = true; }
                    catch (NotSupportedException) { }
                }
                if (props || (!queued && writeJson))
                {
                    var json = JsonConvert.SerializeObject(exports, Formatting.Indented);
                    WriteFile(Path.Combine(outDir, f.PathWithoutExtension + ".json"), System.Text.Encoding.UTF8.GetBytes(json));
                    jsons++;
                    if (props)
                        foreach (var dep in FollowedReferences(provider, json))
                            if (seen.Add(dep.Path)) { queue.Enqueue(dep); followed++; }
                }
            }
            catch (Exception e)
            {
                failed++;
                Log.Error("{Path}: {Err}", f.Path, e.Message);
            }
        }

        var results = (session.HasQueuedItems ? await session.RunAsync(outDir, options) : [])
            .Concat(animSession.HasQueuedItems ? await animSession.RunAsync(outDir, animOptions) : []).ToList();
        foreach (var r in results.Where(r => !r.Success))
        {
            failed++;
            Log.Error("{Path}: {Err}", r.ObjectPath, r.Error?.Message);
        }
        if (Opts.ContainsKey("v"))
            foreach (var p in results.Where(r => r.Success).SelectMany(r => r.DiskFilePaths ?? []))
                Console.WriteLine(p);

        Console.Error.WriteLine($"exported {results.Count(r => r.Success)} assets, {sounds} sounds, {jsons} json, {raws} loose files, {followed} followed refs -> {outDir} ({failed} failed)");
        return failed == 0 ? 0 : 2;
    }
}
