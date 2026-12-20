using System.Collections.Frozen;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Ranks.Config;
using Ranks.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.GameEvents;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Players;

namespace Ranks.Players;

/// <summary>Saves players after the game events <c>Database.SaveEvents</c> lists, in Events save mode (FR-DB-07).</summary>
/// <remarks>
/// Hooked through <c>HookPost</c> rather than <c>[GameEventHandler]</c>: the operator names the events, and an edit to
/// the list swaps the hooks without a restart. In Timer mode nothing here is hooked.
/// </remarks>
internal sealed class SaveEventHooks
{
    private static readonly MethodInfo HookDefinition =
        typeof(SaveEventHooks).GetMethod(nameof(Hook), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>Every game event SwiftlyS2 defines, keyed by type name ignoring case.</summary>
    /// <remarks>Built on first use, so a server in Timer mode never pays for the scan.</remarks>
    private static readonly Lazy<FrozenDictionary<string, Type>> EventTypes = new(FindEventTypes);

    private readonly ISwiftlyCore _core;
    private readonly ConfigHost<RanksConfig> _config;
    private readonly PlayerSessions _sessions;
    private readonly DetailLog _detail;
    private readonly ILogger _logger;

    /// <remarks>Filled by <see cref="Start"/>, emptied by <see cref="Stop"/>, and swapped between them only on the game thread.</remarks>
    private readonly List<Guid> _hooks = [];

    /// <summary>The <c>SaveEvents</c> list <see cref="_hooks"/> was built from.</summary>
    private string[] _hookedNames = [];

    private volatile bool _running;

    public SaveEventHooks(
        ISwiftlyCore core,
        ConfigHost<RanksConfig> config,
        PlayerSessions sessions,
        DetailLog detail,
        ILogger logger)
    {
        _core = core;
        _config = config;
        _sessions = sessions;
        _detail = detail;
        _logger = logger;
    }

    /// <summary>Hooks the configured events, and follows edits to them, when the sessions save on events.</summary>
    /// <remarks>After <see cref="PlayerSessions.Start"/>, which fixes the save mode.</remarks>
    public void Start()
    {
        if (!_sessions.SavesOnEvents) return;

        _running = true;
        HookAll(_config.Current.Database.SaveEvents);
        _config.Reloaded += OnConfigReloaded;
    }

    /// <summary>Unhooks every save event and stops following edits, before Unload's final flush.</summary>
    public void Stop()
    {
        _config.Reloaded -= OnConfigReloaded;
        _running = false;
        UnhookAll();
    }

    /// <remarks>
    /// Raised on the configuration watcher's thread; the swap waits for the game thread, so no event fires between
    /// the old set going and the new one arriving.
    /// </remarks>
    private void OnConfigReloaded(RanksConfig config)
    {
        var names = config.Database.SaveEvents.ToArray();

        _core.Scheduler.NextTick(() => Rehook(names));
    }

    /// <summary>Unhooks the old set, then hooks <paramref name="names"/>, unless that is the list already hooked.</summary>
    /// <remarks>An edit to any other key in the file arrives here too, and must not repeat the warnings for this list.</remarks>
    private void Rehook(string[] names)
    {
        if (!_running || names.SequenceEqual(_hookedNames, StringComparer.Ordinal)) return;

        UnhookAll();
        HookAll(names);
    }

    private void HookAll(IReadOnlyCollection<string> names)
    {
        var types = Resolve(names);

        foreach (var type in types)
            _hooks.Add((Guid)HookDefinition.MakeGenericMethod(type).Invoke(this, null)!);

        _hookedNames = names.ToArray();

        _detail.Write("Ranks: saving players after {Events}.", string.Join(", ", types.Select(type => type.Name)));
    }

    private void UnhookAll()
    {
        foreach (var hook in _hooks)
            _core.GameEvent.Unhook(hook);

        _hooks.Clear();
    }

    /// <summary>The event types <paramref name="names"/> name, each once, or the default event when none is known.</summary>
    /// <remarks>Warns rather than throws, as a bad number does: a wrong name costs when saves happen, never whether they do.</remarks>
    private List<Type> Resolve(IReadOnlyCollection<string> names)
    {
        var types = new List<Type>();

        foreach (var name in names)
        {
            if (name is not null && EventTypes.Value.TryGetValue(name, out var type))
            {
                if (!types.Contains(type)) types.Add(type);
                continue;
            }

            _logger.LogWarning("Ranks: Database.SaveEvents lists '{Name}', which is not a SwiftlyS2 game event; skipped.", name);
        }

        if (types.Count > 0) return types;

        _logger.LogWarning(
            "Ranks: Database.SaveEvents lists no known game event; saving after {Default}.", DatabaseOptions.DefaultSaveEvent);

        return [typeof(EventRoundEnd)];
    }

    /// <remarks>
    /// Generic because <c>HookPost</c> is, and <see cref="HookAll"/> closes it over each resolved type.
    /// <see cref="FindEventTypes"/> admits only types that meet its constraint, so every one closes.
    /// </remarks>
    private Guid Hook<T>() where T : IGameEvent<T> => _core.GameEvent.HookPost<T>(OnEvent);

    /// <summary>Queues a save of the humans <paramref name="e"/> names, or of everyone when its type names nobody.</summary>
    /// <remarks>
    /// The save waits for the next tick, so it carries what core's own handler scored for this same event, whichever
    /// post hook the framework ran first. The event object is only valid during this call.
    /// </remarks>
    private HookResult OnEvent<T>(T e) where T : IGameEvent<T>
    {
        var properties = PlayerProperties<T>.All;

        if (properties.Length == 0)
        {
            _core.Scheduler.NextTick(SaveEveryone);
            return HookResult.Continue;
        }

        var steamIds = NamedHumans(e, properties);
        if (steamIds.Count > 0) _core.Scheduler.NextTick(() => SavePlayers(steamIds));

        return HookResult.Continue;
    }

    /// <summary>The SteamIDs of the players <paramref name="e"/> names, each once, skipping empty fields and bots.</summary>
    private static List<ulong> NamedHumans<T>(T e, PropertyInfo[] properties)
    {
        var steamIds = new List<ulong>(properties.Length);

        foreach (var property in properties)
            if (property.GetValue(e) is IPlayer { IsFakeClient: false } player && !steamIds.Contains(player.SteamID))
                steamIds.Add(player.SteamID);

        return steamIds;
    }

    private void SaveEveryone() => _ = _sessions.SaveAllAsync();

    private void SavePlayers(List<ulong> steamIds)
    {
        foreach (var steamId in steamIds)
            _ = _sessions.SavePlayerAsync(steamId);
    }

    /// <remarks>
    /// The interfaces in <c>SwiftlyS2.Shared.GameEventDefinitions</c> that satisfy <c>HookPost</c>'s constraint, which
    /// are the names the operator writes; the host's implementations live in another namespace.
    /// </remarks>
    private static FrozenDictionary<string, Type> FindEventTypes() =>
        typeof(EventRoundEnd).Assembly.GetExportedTypes()
            .Where(type => type.IsInterface && type.Namespace == typeof(EventRoundEnd).Namespace && IsGameEvent(type))
            .DistinctBy(type => type.Name, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(type => type.Name, StringComparer.OrdinalIgnoreCase);

    private static bool IsGameEvent(Type type) =>
        Array.Exists(type.GetInterfaces(), contract =>
            contract.IsGenericType &&
            contract.GetGenericTypeDefinition() == typeof(IGameEvent<>) &&
            contract.GetGenericArguments()[0] == type);

    /// <summary>The <c>IPlayer</c> properties of <typeparamref name="T"/>, read once per event type.</summary>
    private static class PlayerProperties<T>
    {
        public static readonly PropertyInfo[] All =
            Array.FindAll(typeof(T).GetProperties(), property => property.PropertyType == typeof(IPlayer));
    }
}
