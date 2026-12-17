using Brio.Game.GPose;
using Brio.IPC;
using Brio.Resources;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Brio.Game.Actor;

// Fork: play animations from the local player's own Penumbra mods on any actor.
//
// A Penumbra animation mod replaces the files of an existing game animation (for example an emote).
// The modded version only plays on an actor whose collection has that mod enabled, which is not the
// case for other players (Mare-style sync services give them a temporary collection of their own).
//
// This service lists the animations the enabled mods of the local player's collection replace. To
// play one on another actor it injects just those animation files (resolved through the local
// player's collection) into the target's current collection as a temporary mod, so the target keeps
// the rest of its look, then the caller plays the matching action timeline.
public partial class ModAnimationService : IDisposable
{
    public record ModAnimationEntry(string ModDirectory, string ModName, string Key, string DisplayName, ushort[] TimelineIds);

    private const string TemporaryModTag = "BrioFork_ModAnimations";
    private const int TemporaryModPriority = 99999;

    private static readonly string[] AnimationExtensions = [".pap", ".tmb"];
    private static readonly string[] InjectedExtensions = [".pap", ".tmb", ".avfx", ".atex", ".scd", ".skp", ".eid"];

    // Player race codes (male, female pairs). Used to fill in races a mod does not ship animations for.
    private static readonly string[] PlayerRaceCodes =
    [
        "c0101", "c0201", "c0301", "c0401", "c0501", "c0601", "c0701", "c0801", "c0901",
        "c1001", "c1101", "c1201", "c1301", "c1401", "c1501", "c1601", "c1701", "c1801",
    ];

    private readonly PenumbraService _penumbraService;
    private readonly GPoseService _gPoseService;
    private readonly IFramework _framework;
    private readonly IDataManager _dataManager;
    private readonly GameDataProvider _gameDataProvider;

    private readonly HashSet<Guid> _touchedCollections = [];
    private Dictionary<string, List<ushort>>? _timelinesByKey;
    private Dictionary<ushort, string>? _emoteNamesByTimeline;

    // mod directory -> all game paths (of injected types) the mod can replace, across all of its options
    private Dictionary<string, HashSet<string>> _modGamePaths = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ModAnimationEntry> Entries { get; private set; } = [];
    public bool IsScanning { get; private set; }
    public string Status { get; private set; } = "Not scanned yet.";

    public ModAnimationService(PenumbraService penumbraService, GPoseService gPoseService, IFramework framework, IDataManager dataManager, GameDataProvider gameDataProvider)
    {
        _penumbraService = penumbraService;
        _gPoseService = gPoseService;
        _framework = framework;
        _dataManager = dataManager;
        _gameDataProvider = gameDataProvider;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    //
    // Scanning
    //

    public async Task ScanAsync()
    {
        if(IsScanning)
            return;

        IsScanning = true;
        Status = "Scanning mods...";

        try
        {
            if(_penumbraService.IsAvailable == false)
            {
                Status = "Penumbra is not available.";
                return;
            }

            var (collection, enabledMods, modRoot) = await _framework.RunOnFrameworkThread(() =>
            {
                var coll = _penumbraService.GetLocalPlayerCollectionGuid();
                var mods = coll.HasValue ? _penumbraService.GetEnabledMods(coll.Value) : [];
                return (coll, mods, _penumbraService.GetModRootDirectory());
            }).ConfigureAwait(false);

            if(collection is null || string.IsNullOrEmpty(modRoot))
            {
                Status = "Could not read your Penumbra collection.";
                return;
            }

            var result = await Task.Run(() => BuildEntries(enabledMods, modRoot)).ConfigureAwait(false);

            Entries = result;
            Status = $"{result.Count} animations from {result.Select(e => e.ModDirectory).Distinct().Count()} mods.";
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Mod animation scan failed");
            Status = "Scan failed, see /xllog.";
        }
        finally
        {
            IsScanning = false;
        }
    }

    private List<ModAnimationEntry> BuildEntries(Dictionary<string, string> enabledMods, string modRoot)
    {
        var timelinesByKey = GetTimelinesByKey();
        var emoteNames = GetEmoteNamesByTimeline();

        var modGamePaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<ModAnimationEntry>();

        foreach(var (modDirectory, modName) in enabledMods)
        {
            var modPath = Path.Combine(modRoot, modDirectory);
            if(Directory.Exists(modPath) == false)
                continue;

            var gamePaths = ReadModGamePaths(modPath);
            if(gamePaths.Count == 0)
                continue;

            modGamePaths[modDirectory] = gamePaths;

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var gamePath in gamePaths.Where(p => AnimationExtensions.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase))))
            {
                var key = MatchTimelineKey(gamePath, timelinesByKey);
                if(key != null)
                    keys.Add(key);
            }

            foreach(var key in keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                var ids = timelinesByKey[key].ToArray();
                var emote = ids.Select(id => emoteNames.TryGetValue(id, out var n) ? n : null).FirstOrDefault(n => n != null);
                var display = emote != null ? $"{emote} ({key})" : key;

                entries.Add(new ModAnimationEntry(modDirectory, modName, key, display, ids));
            }
        }

        _modGamePaths = modGamePaths;

        return entries;
    }

    // All game paths a mod can redirect (default option, every option of every group, file swaps).
    private static HashSet<string> ReadModGamePaths(string modPath)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var files = new List<string>();
        var defaultFile = Path.Combine(modPath, "default_mod.json");
        if(File.Exists(defaultFile))
            files.Add(defaultFile);
        files.AddRange(Directory.EnumerateFiles(modPath, "group_*.json", SearchOption.TopDirectoryOnly));

        foreach(var file in files)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                CollectGamePaths(document.RootElement, result);

                if(document.RootElement.TryGetProperty("Options", out var options) && options.ValueKind == JsonValueKind.Array)
                {
                    foreach(var option in options.EnumerateArray())
                        CollectGamePaths(option, result);
                }

                // Combining groups keep their file sets in "Containers".
                if(document.RootElement.TryGetProperty("Containers", out var containers) && containers.ValueKind == JsonValueKind.Array)
                {
                    foreach(var container in containers.EnumerateArray())
                        CollectGamePaths(container, result);
                }
            }
            catch(Exception ex)
            {
                Brio.Log.Verbose(ex, "Could not read mod file {file}", file);
            }
        }

        return result;
    }

    private static void CollectGamePaths(JsonElement element, HashSet<string> result)
    {
        if(element.ValueKind != JsonValueKind.Object)
            return;

        foreach(var property in new[] { "Files", "FileSwaps" })
        {
            if(element.TryGetProperty(property, out var map) && map.ValueKind == JsonValueKind.Object)
            {
                foreach(var entry in map.EnumerateObject())
                {
                    var gamePath = entry.Name.Replace('\\', '/').ToLowerInvariant();
                    if(InjectedExtensions.Any(e => gamePath.EndsWith(e, StringComparison.Ordinal)))
                        result.Add(gamePath);
                }
            }
        }
    }

    // pap: chara/human/c0101/animation/a0001/bt_common/emote/dance01.pap -> emote/dance01
    // tmb: chara/action/emote/dance01.tmb -> emote/dance01
    // Tries progressively shorter tails of the path until one is a known ActionTimeline key.
    private static string? MatchTimelineKey(string gamePath, Dictionary<string, List<ushort>> timelinesByKey)
    {
        var withoutExtension = gamePath[..gamePath.LastIndexOf('.')];
        var segments = withoutExtension.Split('/');

        for(int start = 1; start < segments.Length; start++)
        {
            var candidate = string.Join('/', segments[start..]);
            if(timelinesByKey.ContainsKey(candidate))
                return candidate;
        }

        return null;
    }

    private Dictionary<string, List<ushort>> GetTimelinesByKey()
    {
        if(_timelinesByKey != null)
            return _timelinesByKey;

        var result = new Dictionary<string, List<ushort>>(StringComparer.OrdinalIgnoreCase);
        foreach(var timeline in _gameDataProvider.ActionTimelines)
        {
            var key = timeline.Key.ExtractText();
            if(string.IsNullOrWhiteSpace(key) || timeline.RowId > ushort.MaxValue)
                continue;

            key = key.Replace('\\', '/').Trim().ToLowerInvariant();
            if(!result.TryGetValue(key, out var list))
                result[key] = list = [];

            list.Add((ushort)timeline.RowId);
        }

        return _timelinesByKey = result;
    }

    private Dictionary<ushort, string> GetEmoteNamesByTimeline()
    {
        if(_emoteNamesByTimeline != null)
            return _emoteNamesByTimeline;

        var result = new Dictionary<ushort, string>();
        foreach(var emote in _dataManager.GetExcelSheet<Emote>())
        {
            var name = emote.Name.ExtractText();
            if(string.IsNullOrWhiteSpace(name))
                continue;

            foreach(var timeline in emote.ActionTimeline)
            {
                if(timeline.RowId == 0 || timeline.RowId > ushort.MaxValue)
                    continue;

                result.TryAdd((ushort)timeline.RowId, name);
            }
        }

        return _emoteNamesByTimeline = result;
    }

    //
    // Applying
    //

    // Injects the entry's mod animation files into the target's collection. Returns false if nothing could be done.
    // Must be called on the framework thread. The caller plays the timeline a few ticks later.
    public bool PrepareForActor(IGameObject target, ModAnimationEntry entry, out string message)
    {
        message = string.Empty;

        if(_penumbraService.IsAvailable == false)
        {
            message = "Penumbra is not available.";
            return false;
        }

        var targetCollection = _penumbraService.GetCollectionGuidForObject(target);
        if(targetCollection is null || targetCollection == Guid.Empty)
        {
            message = "Could not find the actor's Penumbra collection.";
            return false;
        }

        var collectionName = _penumbraService.GetCollectionForObject(target);

        // Same collection as the local player: the mod already applies.
        if(targetCollection == _penumbraService.GetLocalPlayerCollectionGuid())
        {
            message = $"Actor uses your collection ({collectionName}), playing directly.";
            return true;
        }

        if(!_modGamePaths.TryGetValue(entry.ModDirectory, out var gamePaths))
        {
            message = "Mod not found, scan again.";
            return false;
        }

        var redirects = BuildRedirects(gamePaths);
        if(redirects.Count == 0)
        {
            message = "None of this mod's animation files are active in your collection.";
            return false;
        }

        // One injected mod per collection; replace what was injected before.
        var result = _penumbraService.AddTemporaryFileMod(TemporaryModTag, targetCollection.Value, redirects, TemporaryModPriority);
        if(result != Penumbra.Api.Enums.PenumbraApiEc.Success)
        {
            message = $"Penumbra refused the animation files ({result}).";
            return false;
        }

        _touchedCollections.Add(targetCollection.Value);
        var animationCount = redirects.Keys.Count(k => k.EndsWith(".pap", StringComparison.OrdinalIgnoreCase));
        Brio.Log.Info("Injected {count} files ({paps} pap) from {mod} into collection {name} {coll} for {key}", redirects.Count, animationCount, entry.ModName, collectionName, targetCollection.Value, entry.Key);
        foreach(var (gamePath, file) in redirects.Where(r => r.Key.Contains(entry.Key, StringComparison.OrdinalIgnoreCase)))
            Brio.Log.Info("  {gamePath} -> {file}", gamePath, file);

        message = $"Injected {redirects.Count} files ({animationCount} animations) into '{collectionName}'.";
        return true;
    }

    private Dictionary<string, string> BuildRedirects(HashSet<string> gamePaths)
    {
        var redirects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach(var gamePath in gamePaths)
        {
            var resolved = _penumbraService.ResolvePlayerPath(gamePath);
            if(string.IsNullOrEmpty(resolved) || string.Equals(resolved.Replace('\\', '/'), gamePath, StringComparison.OrdinalIgnoreCase))
                continue; // not active for the selected options of this mod

            redirects[gamePath] = resolved;
        }

        // Fill in races the mod has no animation for, so the target plays it whatever its race.
        var byTail = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach(var (gamePath, file) in redirects)
        {
            var match = RaceCodeRegex().Match(gamePath);
            if(!match.Success || !gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))
                continue;

            var tail = gamePath[(match.Index + match.Length)..];
            if(!byTail.TryGetValue(tail, out var races))
                byTail[tail] = races = new(StringComparer.OrdinalIgnoreCase);

            races[match.Groups[1].Value] = file;
        }

        foreach(var (tail, races) in byTail)
        {
            foreach(var race in PlayerRaceCodes)
            {
                if(races.ContainsKey(race))
                    continue;

                var source = PickSourceRace(race, races);
                if(source != null)
                    redirects.TryAdd($"chara/human/{race}{tail}", races[source]);
            }
        }

        return redirects;
    }

    // Same gender first (odd race number = male), then anything.
    private static string? PickSourceRace(string targetRace, Dictionary<string, string> available)
    {
        bool targetMale = int.Parse(targetRace.AsSpan(1, 2)) % 2 == 1;
        return available.Keys.FirstOrDefault(r => (int.Parse(r.AsSpan(1, 2)) % 2 == 1) == targetMale)
            ?? available.Keys.FirstOrDefault();
    }

    public void ClearInjectedAnimations()
    {
        foreach(var collection in _touchedCollections)
        {
            try
            {
                _penumbraService.RemoveTemporaryFileMod(TemporaryModTag, collection, TemporaryModPriority);
            }
            catch(Exception ex)
            {
                Brio.Log.Verbose(ex, "Could not remove injected animations from {coll}", collection);
            }
        }

        _touchedCollections.Clear();
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(newState == false)
            ClearInjectedAnimations();
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        ClearInjectedAnimations();
    }

    [GeneratedRegex(@"chara/human/(c\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex RaceCodeRegex();
}
