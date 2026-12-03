namespace Server.Engine;

// RA-15: the only CRUCIBLE_* engine switches that serve passes to the engine. The filter fails
// closed: any CRUCIBLE_* name not on this list is dropped from the engine environment. Mirrors
// server/backend.py ENGINE_KEEP_SWITCHES (tests/test_switch_lists.py checks the Python set).
public static class EngineEnvironment
{
    public static readonly IReadOnlySet<string> KeepSwitches = new HashSet<string>
    {
        "CRUCIBLE_ABLATE", "CRUCIBLE_ABLATE_MODE", "CRUCIBLE_COMPACT_STATE",
        "CRUCIBLE_DECODE_RING", "CRUCIBLE_DRAFT_CHAIN", "CRUCIBLE_DRAFT_HEAD", "CRUCIBLE_EXACT",
        "CRUCIBLE_EXACT_RESUME", "CRUCIBLE_TWIN", "CRUCIBLE_FUSE", "CRUCIBLE_GDN_VERIFY",
        "CRUCIBLE_HC_MIX_HI", "CRUCIBLE_HC_WMMA", "CRUCIBLE_LAZY_SHADOW", "CRUCIBLE_LOOKAHEAD",
        "CRUCIBLE_LOOKAHEAD_MIB", "CRUCIBLE_MOE_B128", "CRUCIBLE_MTP_SIDECAR", "CRUCIBLE_PACKED_ROWS",
        "CRUCIBLE_PERSISTENT_GDN", "CRUCIBLE_PF_EXACT_SPLIT", "CRUCIBLE_PF_FX_LEAD",
        "CRUCIBLE_PF_GDN_EAGER", "CRUCIBLE_PF_GDN_MICRO", "CRUCIBLE_PF_HC_FUSED",
        "CRUCIBLE_PF_LAUNCH_ROWS", "CRUCIBLE_PF_MOE_RM", "CRUCIBLE_PF_PAD_H", "CRUCIBLE_PF_PRUNE",
        "CRUCIBLE_PF_QSA_ROWS", "CRUCIBLE_PF_STAGE_SHARE", "CRUCIBLE_PF_TILES", "CRUCIBLE_PLE_BF16",
        "CRUCIBLE_PLE_FETCH", "CRUCIBLE_PLE_HOST", "CRUCIBLE_PLE_TRACE", "CRUCIBLE_PROFILE",
        "CRUCIBLE_ROPE_MODE", "CRUCIBLE_SERVE_PROFILE", "CRUCIBLE_SPEC_SPAN", "CRUCIBLE_SPEC_STATS",
        "CRUCIBLE_STATE_CACHE", "CRUCIBLE_STATIC_CACHE", "CRUCIBLE_TUNE_ROWS",
        "CRUCIBLE_VERIFY_QSA_CHECK", "CRUCIBLE_WARMUP",
    };

    // Server-only variables the engine must never see (not switches).
    public static readonly IReadOnlySet<string> ServerOnly = new HashSet<string>
    {
        "CRUCIBLE_NO_UPDATE_CHECK", "CRUCIBLE_ALLOWED_HOSTS",
    };

    // Split an environment into what the engine keeps and the CRUCIBLE_* names it drops.
    public static (Dictionary<string, string?> Kept, List<string> Removed) Filter(
        IReadOnlyDictionary<string, string?> environment)
    {
        var removed = environment.Keys
            .Where(name => name.StartsWith("CRUCIBLE_") && !KeepSwitches.Contains(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        var dropped = removed.Concat(ServerOnly).ToHashSet(StringComparer.Ordinal);
        var kept = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in environment)
            if (!dropped.Contains(name)) kept[name] = value;
        // Report only the ignored engine switches, not the server settings.
        var reported = removed.Where(name => name != "CRUCIBLE_ALLOWED_HOSTS" && !ServerOnly.Contains(name)).ToList();
        return (kept, reported);
    }
}
