namespace DataAccess.Services.Advances;

/// <summary>
/// appsettings.json SettlementRules section.
/// </summary>
public sealed class SettlementRulesOptions
{
    public const string SectionName = "SettlementRules";

    /// <summary>
    /// true (default): an "RD Adj" line needs an RD account, must have enough
    /// balance, and debits the account.
    /// false: an "RD Adj" line is recorded on the invoice with no account and no
    /// balance check or debit (shops that keep RD manually).
    /// </summary>
    public bool RequireRdBalance { get; set; } = true;
}
