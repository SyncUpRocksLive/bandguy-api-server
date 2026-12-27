namespace SyncUpRocks.Data.Access.Quotas;

/// <summary>
/// The owner a quota is charged to: one musician account or one band. Limits never apply across both, so every quota
/// check has to name its subject instead of assuming the calling account.
/// </summary>
public readonly record struct QuotaSubject(QuotaSubjectKind Kind, long Id)
{
    public static QuotaSubject Musician(long id) => new(QuotaSubjectKind.Musician, id);

    public static QuotaSubject Band(long id) => new(QuotaSubjectKind.Band, id);

    public bool IsBand => Kind == QuotaSubjectKind.Band;

    public override string ToString() => $"{(IsBand ? "band" : "musician")}:{Id}";
}

public enum QuotaSubjectKind
{
    Musician,
    Band
}
