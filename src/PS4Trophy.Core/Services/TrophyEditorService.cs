using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Models;

namespace PS4Trophy.Core.Services;

/// <summary>
/// Motor de regras de negócio para Autopop, Edição Individual, Custom Timestamps (Delta/Proporcional),
/// Bloqueio/Reset e Resign em conjunto único ou em lote.
/// </summary>
public sealed class TrophyEditorService
{
    private readonly TrophyMatchingService _matcher;

    public TrophyEditorService(TrophyMatchingService? matcher = null)
    {
        _matcher = matcher ?? new TrophyMatchingService();
    }

    public int ApplyAutopop(TrophyBinaryDocument doc, AutopopOptions options)
    {
        var targets = FilterTrophies(doc.Trophies, options.Scope, options.TargetGroupIds, options.TargetTrophyIds)
            .Where(t => !options.PreserveAlreadyUnlocked || !t.IsUnlocked)
            .ToList();

        if (targets.Count == 0)
            return 0;

        if (options.PlatinumLast)
        {
            targets = targets
                .OrderBy(t => t.Grade == TrophyGrade.Platinum ? 1 : 0)
                .ThenBy(t => t.Id)
                .ToList();
        }

        DateTime baseUtc = DateTime.SpecifyKind(options.BaseTimestampUtc.ToUniversalTime(), DateTimeKind.Utc);
        int step = Math.Max(0, options.IntervalSeconds);

        for (int i = 0; i < targets.Count; i++)
        {
            DateTime unlockTime = baseUtc.AddSeconds((double)i * step);
            doc.UnlockTrophy(targets[i].Id, unlockTime, unlockTime);
        }

        if (!string.IsNullOrWhiteSpace(options.ResignAccountIdHex))
            doc.SetAccountId(options.ResignAccountIdHex);

        return targets.Count;
    }

    public IReadOnlyList<TrophyMatchResult> PreviewCustomTimestamps(
        TrophyBinaryDocument doc,
        IReadOnlyList<PsnProfileTrophyRecord> profileTrophies,
        CustomTimestampOptions options)
    {
        var scopedIds = FilterTrophies(doc.Trophies, options.Scope, options.TargetGroupIds, options.TargetTrophyIds)
            .Select(t => t.Id)
            .ToHashSet();

        var matches = _matcher.MatchTrophies(doc.Trophies, profileTrophies);

        // Calcula janela original considerando apenas troféus selecionados que possuem data no perfil remoto
        var validRemoteDates = matches
            .Where(m => scopedIds.Contains(m.Local.Id) && m.Remote?.UnlockedAtUtc != null)
            .Select(m => m.Remote!.UnlockedAtUtc!.Value)
            .ToList();

        if (validRemoteDates.Count == 0)
        {
            return matches.Select(m => new TrophyMatchResult(
                m.Local.Id,
                m.Local.Name,
                m.Remote?.Title,
                m.Remote?.UnlockedAtUtc,
                null,
                m.Strategy,
                m.Confidence)).ToList();
        }

        DateTime origFirst = validRemoteDates.Min();
        DateTime origLast = validRemoteDates.Max();
        DateTime targetLast = DateTime.SpecifyKind(options.NewLastTrophyUtc.ToUniversalTime(), DateTimeKind.Utc);
        DateTime? targetFirst = options.NewFirstTrophyUtc.HasValue
            ? DateTime.SpecifyKind(options.NewFirstTrophyUtc.Value.ToUniversalTime(), DateTimeKind.Utc)
            : null;

        TimeSpan origSpan = origLast - origFirst;
        TimeSpan delta = targetLast - origLast;
        bool useProportional = targetFirst.HasValue && origSpan.TotalSeconds > 0;
        TimeSpan newSpan = targetFirst.HasValue ? targetLast - targetFirst.Value : origSpan;

        var results = new List<TrophyMatchResult>(matches.Count);
        foreach (var (local, remote, strategy, confidence) in matches)
        {
            DateTime? planned = null;
            if (scopedIds.Contains(local.Id) && remote?.UnlockedAtUtc is DateTime remoteUtc)
            {
                if (useProportional && targetFirst.HasValue)
                {
                    double ratio = (remoteUtc - origFirst).TotalSeconds / origSpan.TotalSeconds;
                    planned = targetFirst.Value.AddSeconds(ratio * newSpan.TotalSeconds);
                }
                else
                {
                    planned = remoteUtc + delta;
                }
            }

            results.Add(new TrophyMatchResult(
                local.Id,
                local.Name,
                remote?.Title,
                remote?.UnlockedAtUtc,
                planned,
                strategy,
                confidence));
        }

        return results;
    }

    public int ApplyCustomTimestamps(
        TrophyBinaryDocument doc,
        IReadOnlyList<PsnProfileTrophyRecord> profileTrophies,
        CustomTimestampOptions options)
    {
        var plan = PreviewCustomTimestamps(doc, profileTrophies, options);
        int applied = 0;

        foreach (var item in plan)
        {
            if (!item.PlannedNewUtc.HasValue) continue;
            var local = doc.Trophies.First(t => t.Id == item.TrophyId);
            if (!options.UnlockMissingMatches && !local.IsUnlocked) continue;

            doc.UnlockTrophy(item.TrophyId, item.PlannedNewUtc.Value, item.PlannedNewUtc.Value);
            applied++;
        }

        if (applied > 0 && !string.IsNullOrWhiteSpace(options.ResignAccountIdHex))
            doc.SetAccountId(options.ResignAccountIdHex);

        return applied;
    }

    public int LockTrophies(
        TrophyBinaryDocument doc,
        TrophyScopeMode scope,
        IReadOnlyCollection<int>? groupIds = null,
        IReadOnlyCollection<int>? trophyIds = null)
    {
        var targets = FilterTrophies(doc.Trophies, scope, groupIds, trophyIds).ToList();
        foreach (var trophy in targets)
            doc.LockTrophy(trophy.Id);
        return targets.Count;
    }

    public static IEnumerable<TrophyEntry> FilterTrophies(
        IEnumerable<TrophyEntry> trophies,
        TrophyScopeMode scope,
        IReadOnlyCollection<int>? groupIds,
        IReadOnlyCollection<int>? trophyIds)
    {
        return scope switch
        {
            TrophyScopeMode.BaseGameOnly => trophies.Where(t => t.GroupId <= 0),
            TrophyScopeMode.SpecificGroups => groupIds is { Count: > 0 }
                ? trophies.Where(t => groupIds.Contains(t.GroupId <= 0 ? -1 : t.GroupId))
                : Enumerable.Empty<TrophyEntry>(),
            TrophyScopeMode.SpecificTrophies => trophyIds is { Count: > 0 }
                ? trophies.Where(t => trophyIds.Contains(t.Id))
                : Enumerable.Empty<TrophyEntry>(),
            _ => trophies
        };
    }
}
