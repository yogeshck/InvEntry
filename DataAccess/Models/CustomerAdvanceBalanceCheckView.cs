using System;
using System.Collections.Generic;

namespace DataAccess.Models;

public partial class CustomerAdvanceBalanceCheckView
{
    public int AdvanceAccountGkey { get; set; }

    public string AccountNbr { get; set; } = null!;

    public int CustGkey { get; set; }

    public decimal CachedBalanceAmount { get; set; }

    public decimal LedgerBalanceAmount { get; set; }

    public decimal CachedBalanceWeight { get; set; }

    public decimal LedgerBalanceWeight { get; set; }
}
