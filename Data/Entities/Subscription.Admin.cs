namespace ClassKendraAPI.Data.Entities;

// Our additions to the generated Subscription (kept in a separate file so "Reverse Engineer" doesn't overwrite them).
// Columns come from Database/2026-12-11-plan-admin-renewals.sql. If you re-scaffold and EF adds them to Subscription.cs, delete them here.
public partial class Subscription
{
    /// <summary>Razorpay (the app's payment link), or set on the Admin screen: Cash, Bank, UPI, Cheque, Free. Null = older rows.</summary>
    public string? PaidVia { get; set; }

    /// <summary>Admin's note, e.g. "NEFT ref 1234, 12 Dec".</summary>
    public string? Note { get; set; }
}
