namespace PS4Trophy.Core.Models;

/// <summary>
/// Grade oficial de cada troféu no PlayStation 4 (compatível com tbl_trophy_flag e TRPTITLE.DAT).
/// </summary>
public enum TrophyGrade
{
    Platinum = 1,
    Gold = 2,
    Silver = 3,
    Bronze = 4
}

/// <summary>
/// Escopo de seleção para operações em lote (Autopop, Custom Timestamps, Bloqueio).
/// </summary>
public enum TrophyScopeMode
{
    All = 0,
    BaseGameOnly = 1,
    SpecificGroups = 2,
    SpecificTrophies = 3
}

/// <summary>
/// Representa um troféu individual unificando metadados (DB/SFM) e estado binário (.DAT).
/// </summary>
public sealed class TrophyEntry
{
    public int Id { get; set; }
    public TrophyGrade Grade { get; set; } = TrophyGrade.Bronze;
    public bool IsHidden { get; set; }

    /// <summary>
    /// Convenção unificada: -1 ou 0 = Jogo Base; >= 1 = DLC 1, DLC 2, etc.
    /// </summary>
    public int GroupId { get; set; } = -1;

    public string GroupLabel => GroupId <= 0 ? "Jogo Base" : $"DLC {GroupId}";
    public string GradeLabel => Grade switch
    {
        TrophyGrade.Platinum => "Platina",
        TrophyGrade.Gold => "Ouro",
        TrophyGrade.Silver => "Prata",
        _ => "Bronze"
    };

    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public bool IsUnlocked { get; set; }
    public DateTime? UnlockedAtUtc { get; set; }
    public DateTime? SecondaryTimestampUtc { get; set; }

    public long TitleRecordOffset { get; set; }
    public long? TransRecordOffset { get; set; }
}

/// <summary>
/// Documento completo carregado a partir de TRPTITLE.DAT e TRPTRANS.DAT.
/// </summary>
public sealed class TrophySetSummary
{
    public string NpwrId { get; init; } = string.Empty;
    public string CusaId { get; init; } = string.Empty;
    public string GameTitle { get; set; } = string.Empty;
    public string AccountIdHex { get; set; } = string.Empty;
    public int TotalCount { get; init; }
    public int UnlockedCount { get; init; }
    public int BaseCount { get; init; }
    public int DlcGroupCount { get; init; }
    public IReadOnlyList<int> AvailableGroups { get; init; } = Array.Empty<int>();
    public IReadOnlyList<TrophyEntry> Trophies { get; init; } = Array.Empty<TrophyEntry>();
}

/// <summary>
/// Opções para Autopop configurável em jogo único ou em lote.
/// </summary>
public sealed record AutopopOptions(
    DateTime BaseTimestampUtc,
    TrophyScopeMode Scope = TrophyScopeMode.All,
    IReadOnlyCollection<int>? TargetGroupIds = null,
    IReadOnlyCollection<int>? TargetTrophyIds = null,
    int IntervalSeconds = 0,
    bool PlatinumLast = true,
    bool PreserveAlreadyUnlocked = false,
    string? ResignAccountIdHex = null);

/// <summary>
/// Opções para Custom Timestamps baseado em perfil legítimo (deslocamento delta ou escala proporcional).
/// </summary>
public sealed record CustomTimestampOptions(
    DateTime NewLastTrophyUtc,
    DateTime? NewFirstTrophyUtc = null,
    TrophyScopeMode Scope = TrophyScopeMode.All,
    IReadOnlyCollection<int>? TargetGroupIds = null,
    IReadOnlyCollection<int>? TargetTrophyIds = null,
    bool UnlockMissingMatches = true,
    string? ResignAccountIdHex = null);

/// <summary>
/// Entrada de troféu capturada de um perfil platinador (PSNProfiles).
/// </summary>
public sealed record PsnProfileTrophyRecord(
    int SeqIndex,
    string Title,
    TrophyGrade? Grade,
    string GroupLabel,
    DateTime? UnlockedAtUtc);

/// <summary>
/// Metadado de troféu lido de trophy_local.db ou TROPCONF.SFM.
/// </summary>
public sealed record TrophyMetadataItem(
    int TrophyId,
    string Name,
    string Description,
    TrophyGrade Grade,
    int GroupId,
    bool IsHidden);

/// <summary>
/// Resultado detalhado do pareamento entre troféus do jogo local e um perfil do PSNProfiles.
/// </summary>
public sealed record TrophyMatchResult(
    int TrophyId,
    string LocalName,
    string? MatchedRemoteName,
    DateTime? OriginalRemoteUtc,
    DateTime? PlannedNewUtc,
    string MatchStrategy,
    double Confidence);
