using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Criware;
using CUE4Parse.UE4.Criware;
using CUE4Parse.UE4.Criware.Decoders;
using CUE4Parse.UE4.Criware.Decoders.HCA;
using CUE4Parse.UE4.Criware.Readers;
using Newtonsoft.Json;

namespace FModel.Cli;

// CRI ADX2 cue sheets (SoundAtomCueSheet) -> one 16-bit PCM WAV per waveform plus a manifest per cue sheet
// that says what each line is for: cue name, game category, a plain-English context, and the subtitle text
// the game has for that character.
public static class Audio
{
    public static int Export(DefaultFileProvider provider, IEnumerable<CUE4Parse.FileProvider.Objects.GameFile> files, string outDir, string gameDir, ulong hcaKey)
    {
        var cri = new CriWareProvider(provider, gameDir);
        int sheets = 0, wavs = 0, failed = 0;
        foreach (var f in files)
        {
            USoundAtomCueSheet? sheet;
            try { sheet = provider.LoadPackage(f).GetExports().OfType<USoundAtomCueSheet>().FirstOrDefault(); }
            catch (Exception e) { Console.Error.WriteLine($"{f.Path}: {e.Message}"); failed++; continue; }
            if (sheet is null) continue;

            var dir = Path.Combine(outDir, sheet.Name);
            Directory.CreateDirectory(dir);
            var cueInfos = sheet.Properties.FirstOrDefault(p => p.Name.Text == "CueInfos") is { } prop
                ? JsonConvert.DeserializeObject<List<CueInfo>>(JsonConvert.SerializeObject(prop.Tag)) ?? []
                : [];
            var categories = cueInfos.ToDictionary(c => c.Name, c => c.CategoryNames, StringComparer.OrdinalIgnoreCase);

            // Every cue gets its own files so names always say which cue they belong to. A waveform that several
            // cues share (e.g. DamageL and DamageFinish1) is written once per cue; waveform_ids show the duplicates.
            var allCues = cri.EnumerateCues(sheet).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var cues = new List<object>();
            var flat = new List<object>(); // <sheet>.files.json: one row per wav with its context
            foreach (var cue in allCues)
            {
                var entries = new List<WaveEntry>();
                for (var i = 0; i < cue.Waves.Count; i++)
                {
                    var wave = cue.Waves[i];
                    var id = wave.Waveform.Streaming == EWaveformStreamType.Memory ? wave.Waveform.Id : 100000 + wave.Waveform.StreamId;
                    var name = $"{sheet.Name}__{cue.Name}{(cue.Waves.Count > 1 ? $"__{i + 1}" : "")}.wav";
                    try { entries.Add(WriteWav(Path.Combine(dir, name), wave.Data, hcaKey) with { Waveform = id }); wavs++; }
                    catch (Exception e) { Console.Error.WriteLine($"{sheet.Name}/{cue.Name}: {e.Message}"); failed++; }
                }
                // Cues with no waveforms of their own are selectors: the game picks one of the variants (HP, awakened, ...)
                // at runtime. Their variants are the cues whose names extend this one.
                var variants = cue.Waves.Count > 0 ? null : allCues
                    .Where(c => c != cue && c.Waves.Count > 0 && c.Name.StartsWith(cue.Name, StringComparison.OrdinalIgnoreCase) && !char.IsDigit(c.Name[cue.Name.Length]))
                    .Select(c => c.Name).ToList();
                var context = CueContext.Describe(cue.Name);
                var cats = categories.GetValueOrDefault(cue.Name) ?? [];
                for (var i = 0; i < entries.Count; i++)
                    flat.Add(new
                    {
                        file = entries[i].File, cue = cue.Name, variation = entries.Count > 1 ? i + 1 : (int?)null, context,
                        categories = cats, seconds = Math.Round(entries[i].Seconds, 3), loop = entries[i].Loop, waveform_id = entries[i].Waveform,
                    });
                cues.Add(new
                {
                    cue = cue.Name,
                    cue_id = cue.CueId,
                    categories = cats,
                    context,
                    waveform_ids = entries.Select(e => e.Waveform),
                    files = entries.Select(e => e.File),
                    seconds = entries.Select(e => Math.Round(e.Seconds, 3)),
                    loop = entries.Select(e => e.Loop),
                    user_data = string.IsNullOrEmpty(cue.UserData) ? null : cue.UserData,
                    selector_variants = variants,
                });
            }

            var manifest = new
            {
                cue_sheet = sheet.Name,
                package = f.PathWithoutExtension,
                character = CueContext.Character(provider, sheet.Name),
                subtitles = CueContext.Subtitles(provider, sheet.Name),
                voice_sets = CueContext.VoiceSets(provider, sheet.Name),
                cues,
            };
            File.WriteAllText(Path.Combine(dir, $"{sheet.Name}.manifest.json"), JsonConvert.SerializeObject(manifest, Formatting.Indented));
            File.WriteAllText(Path.Combine(dir, $"{sheet.Name}.files.json"), JsonConvert.SerializeObject(flat, Formatting.Indented));
            sheets++;
        }
        Console.Error.WriteLine($"wrote {wavs} wav files from {sheets} cue sheets to {outDir} ({failed} failed)");
        return failed == 0 ? 0 : 2;
    }

    private sealed record CueInfo(string Name, string[] CategoryNames);
    private sealed record WaveEntry(string File, double Seconds, object? Loop, int Waveform = 0);

    private static WaveEntry WriteWav(string path, byte[] hcaWithSubkey, ulong key)
    {
        var (subKey, hca) = hcaWithSubkey.ExtractSubKey();
        using var stream = new HcaWaveStream(new MemoryStream(hca), key, subKey);
        var info = stream.Info;
        using var pcm = new MemoryStream();
        stream.CopyTo(pcm);

        var channels = info.ChannelCount;
        var rate = info.SamplingRate;
        var data = pcm.ToArray();
        var hasLoop = info.LoopEnabled && info.LoopEndSample > info.LoopStartSample;

        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        var smplSize = hasLoop ? 8 + 60 : 0;
        w.Write("RIFF"u8); w.Write(4 + 8 + 16 + 8 + data.Length + smplSize); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate);
        w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write(data.Length); w.Write(data);
        if (hasLoop)
        {
            // smpl chunk with one forward loop; end is inclusive in the WAV convention.
            w.Write("smpl"u8); w.Write(60);
            w.Write(0); w.Write(0); w.Write(1_000_000_000 / rate); w.Write(60); w.Write(0); w.Write(0); w.Write(0);
            w.Write(1); w.Write(0);
            w.Write(0); w.Write(0); w.Write(info.LoopStartSample); w.Write(info.LoopEndSample - 1); w.Write(0); w.Write(0);
        }

        object? loop = hasLoop ? new { start_sample = info.LoopStartSample, end_sample = info.LoopEndSample } : null;
        return new WaveEntry(Path.GetFileName(path), data.Length / 2.0 / channels / rate, loop);
    }
}

// Plain-English labels for All's Justice voice cue names, e.g. VoPl39Atk0_AttackUnique2HP or VoPl39Com_DamageL.
public static class CueContext
{
    private static readonly Regex CueRx = new(@"^Vo(?:Pl\d+)?(?<group>[A-Z][a-z]+)(?<set>\d*)_(?<action>.+)$", RegexOptions.Compiled);

    private static readonly (string Prefix, string Text, string Use)[] Actions =
    [
        ("AttackPlusUltraAction", "Plus Ultra (super move) follow-up line", "final"),
        ("AttackPlusUltra", "Plus Ultra (super move) call-out", "final"),
        ("AttackUniqueAir", "Quirk special move (air)", "special"),
        ("AttackUnique", "Quirk special move", "special"),
        ("AttackUnguardable", "unblockable attack", "special"),
        ("AttackLeverAir", "directional attack (air)", "attack"),
        ("AttackLever", "directional attack", "attack"),
        ("AttackAir", "basic combo attack (air)", "attack"),
        ("AttackAwaking", "awakening activation", "special"),
        ("AttackAwake", "attack while awakened", "special"),
        ("AttackCharge", "charged attack", "attack"),
        ("AttackEXAction", "EX action", "special"),
        ("AttackFinish", "combo finisher", "attack"),
        ("AttackProjectile", "projectile attack", "attack"),
        ("AttackStillTime", "time-stop / hold attack", "attack"),
        ("AttackStill", "hold attack", "attack"),
        ("AttackStun", "stun attack", "attack"),
        ("AttackThrow", "throw / grab", "attack"),
        ("AttackSM", "small-to-medium attack", "attack"),
        ("AttackS", "small attack grunt", "attack"),
        ("AttackM", "medium attack grunt", "attack"),
        ("AttackL", "large attack grunt", "attack"),
        ("Attack", "basic combo attack", "attack"),
        ("AwakeGaugeMax", "awakening gauge full", "callout"),
        ("GaugeMax", "Plus Ultra gauge full", "callout"),
        ("FirstAttack", "first attack of the battle", "callout"),
        ("DamageFinish", "defeated (KO'd)", "ko"),
        ("DamageBlowOff", "launched / blown away", "damage"),
        ("DamageKnockDown", "knocked down", "damage"),
        ("DamageGuardBreak", "guard broken", "damage"),
        ("DamageStun", "stunned", "damage"),
        ("DamageSp", "hit by a status effect", "damage"),
        ("DamageS", "taking small damage", "damage"),
        ("DamageM", "taking medium damage", "damage"),
        ("DamageL", "taking large damage", "damage"),
        ("Kill", "KO'ing an opponent", "callout"),
        ("Avoid", "dodge", "movement"),
        ("Dash", "dash", "movement"),
        ("Jump", "jump", "movement"),
        ("Getup", "getting up", "movement"),
        ("Recover", "recovering", "movement"),
        ("GuardJust", "perfect guard", "guard"),
        ("GuardFinish", "guard finisher", "guard"),
        ("Guard", "guarding", "guard"),
        ("SallyFinal", "entering as the last fighter", "entry"),
        ("Sally", "tagging in / entering the fight", "entry"),
        ("SidekickComboCallVictory", "sidekick combo, victory", "victory"),
        ("SidekickComboCall", "calling a sidekick combo", "callout"),
        ("SidekickCall", "calling a sidekick", "callout"),
        ("SidekickEnter", "sidekick entering", "callout"),
        ("SidekickMiss", "sidekick missed", "callout"),
        ("ResultPlus", "result screen (Plus Ultra)", "victory"),
        ("ResultRank", "result screen rank", "victory"),
        ("Enter", "battle intro", "entry"),
        ("Win", "victory", "victory"),
        ("Leave", "tagging out / leaving", "exit"),
    ];

    private static readonly Dictionary<string, string> Statuses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bind"] = "bound", ["Burn"] = "burn", ["Cling"] = "clinging", ["Collapse"] = "decay", ["Compress"] = "compressed",
        ["Dazzle"] = "dazzled", ["Electric"] = "electrocuted", ["Foresee"] = "foresight", ["Freeze"] = "frozen",
        ["Gravity"] = "zero gravity", ["Jerk"] = "jerked", ["Meat"] = "meat", ["SS"] = "special", ["Seal"] = "sealed",
        ["Sleep"] = "asleep", ["Sound"] = "sound",
    };

    public static object Describe(string cueName)
    {
        var m = CueRx.Match(cueName);
        if (!m.Success) return new { description = (string?)null, smash_use = (string?)null };
        var group = m.Groups["group"].Value;
        var action = m.Groups["action"].Value;
        var mods = new List<string>();
        if (action.EndsWith("_Awake")) { mods.Add("while awakened"); action = action[..^6]; }
        if (action.EndsWith("HP") && action.StartsWith("Attack")) { mods.Add("HP variant"); action = action[..^2]; }
        var number = Regex.Match(action, @"\d+$").Value;
        foreach (var (prefix, text, use) in Actions)
        {
            if (!action.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = action[prefix.Length..];
            var detail = prefix == "DamageSp" && Statuses.TryGetValue(rest, out var st) ? $" ({st})" : "";
            if (prefix is "Leave" && rest is "L" or "R") detail = rest == "L" ? " (left)" : " (right)";
            if (number.Length > 0 && prefix is "AttackUnique" or "AttackUniqueAir" or "Attack" or "AttackAir" or "AttackPlusUltraAction" or "Kill" or "DamageFinish")
                detail += $" #{number}";
            return new
            {
                description = text + detail + (mods.Count > 0 ? ", " + string.Join(", ", mods) : ""),
                smash_use = use,
                group = group switch { "Atk" => "attack set", "Com" => "common", "Dem" => "cutscene", "Stt" => "state", _ => group },
                voice_set = m.Groups["set"].Value is { Length: > 0 } s ? int.Parse(s) : (int?)null,
            };
        }
        return new { description = (string?)null, smash_use = (string?)null, group, voice_set = (int?)null };
    }

    private static string? PlId(string sheetName) =>
        Regex.Match(sheetName, @"^VoPl(\d+)$") is { Success: true } m ? $"Pl{int.Parse(m.Groups[1].Value):D3}" : null;

    public static object? Character(IFileProvider provider, string sheetName)
    {
        if (PlId(sheetName) is not { } id) return null;
        return new { id, name = provider.Internationalization.SafeGet("Character_Name", $"{id}_jp", null) };
    }

    // Every subtitle line the game has for this character's in-battle voice, keyed by text id (e.g. VoPl039_Atk_001).
    public static SortedDictionary<string, string>? Subtitles(IFileProvider provider, string sheetName)
    {
        if (PlId(sheetName) is not { } id || !provider.Internationalization.TryGetValue($"Vo{id}_IngameVo", out var lines)) return null;
        return new SortedDictionary<string, string>(lines.ToDictionary(), StringComparer.Ordinal);
    }

    // The customizable voice sets (attack, Plus Ultra, special, victory, entry, chat) from DB/Item, with their lines.
    public static List<object>? VoiceSets(IFileProvider provider, string sheetName)
    {
        if (PlId(sheetName) is not { } id) return null;
        var charId = int.Parse(id[2..]);
        var sets = new List<object>();
        foreach (var (file, kind) in new[] { ("DT_12_Item_VoiceEntry", "entry"), ("DT_13_Item_VoiceVictory", "victory"), ("DT_14_Item_VoiceAttackSet", "attack"),
                     ("DT_15_Item_VoicePlusSet", "plus_ultra"), ("DT_16_Item_VoiceSpecialSet", "special"), ("DT_17_Item_VoiceChat", "chat") })
        {
            if (!provider.TrySaveAsset($"HeroGame/Content/DB/Item/json/{file}.json", out var bytes)) continue;
            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(Encoding.UTF8.GetString(bytes).TrimStart('﻿')) ?? [];
            foreach (var row in rows.Where(r => Convert.ToInt32(r.GetValueOrDefault("CharacterId") ?? -1) == charId))
            {
                var ns = row.GetValueOrDefault("Content_NameSpace") as string ?? "";
                var keys = (row.GetValueOrDefault("Content_Key") as string ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                sets.Add(new
                {
                    kind,
                    item = row.GetValueOrDefault("Name"),
                    asset_id = row.GetValueOrDefault("AssetId"),
                    name = provider.Internationalization.SafeGet(row.GetValueOrDefault("Name_NameSpace") as string ?? "", row.GetValueOrDefault("Name_Key") as string ?? "", null),
                    lines = keys.Select(k => new { key = k, text = provider.Internationalization.SafeGet(ns, k, null) }),
                });
            }
        }
        return sets;
    }
}
