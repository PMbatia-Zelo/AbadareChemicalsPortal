namespace Abadare.Recon.Web.Data;

/// <summary>
/// Accountant: does all the work (no approval step at Abadare). Auditor: reads everything incl. the audit log.
/// SystemAdmin: users, bank accounts, masters and settings; cannot transact.
/// </summary>
public enum UserRole { Accountant, Auditor, SystemAdmin }

public sealed class AppUser
{
    public int Id { get; set; }
    public string FullName { get; set; } = "";
    /// <summary>Journal batch name on exported BC journals (e.g. JANE). Blank = the setting DefaultBatch.</summary>
    public string? BatchName { get; set; }
    /// <summary>Sign-in phone number in +2547XXXXXXXX form. Null until the admin sets it.</summary>
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public UserRole Role { get; set; }
    public string? PinHash { get; set; }
    public int FailedPinAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public bool MustChangePin { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A bank account whose statements are uploaded (Co-op collections KES, Co-op KES and USD current accounts).</summary>
public sealed class BankAccount
{
    /// <summary>Short code, e.g. COOP-COLL.</summary>
    public string Id { get; set; } = "";
    /// <summary>COOP (statement layout); KCB, IM, EQUITY also readable.</summary>
    public string Bank { get; set; } = "COOP";
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Blank = KES; else e.g. USD (the BC currency code).</summary>
    public string Currency { get; set; } = "";
    /// <summary>RECEIPTS (collections: money in matched to customers), PAYMENTS (money out matched to vendors) or BOTH.</summary>
    public string Purpose { get; set; } = "RECEIPTS";
    public string? Paybill { get; set; }
    /// <summary>The BC bank account no. (e.g. BANK001) used on the journals.</summary>
    public string BcBankCode { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public sealed class StatementUpload
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public string BankAccountId { get; set; } = "";
    public string Layout { get; set; } = "";
    public int UploadedById { get; set; }
    public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateOnly? FromDate { get; set; }
    public DateOnly? ToDate { get; set; }
    public int LinesInFile { get; set; }
    public int LinesAdded { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class StatementLine
{
    public long Id { get; set; }
    public int UploadId { get; set; }
    public string BankAccountId { get; set; } = "";
    public DateOnly TxnDate { get; set; }
    public DateOnly ValueDate { get; set; }
    public string Details { get; set; } = "";
    public decimal MoneyIn { get; set; }
    public decimal MoneyOut { get; set; }
    public string? BankRef { get; set; }
    public string DocNo { get; set; } = "";
    /// <summary>The account number the payer typed on the paybill (free text at Abadare).</summary>
    public string? Ref { get; set; }
    public string Channel { get; set; } = "";
    public string? Phone { get; set; }
    public string? Payer { get; set; }
    /// <summary>RouteReference (receipt with a typed reference), NoReference, Reversed, Reversal, MoneyOut.</summary>
    public string Class { get; set; } = "";
    public long? PairedLineId { get; set; }
    public string DedupKey { get; set; } = "";
}

/// <summary>A BC customer or vendor (from the ledger uploads, or a customer/vendor list upload).</summary>
public sealed class Party
{
    /// <summary>C = customer, V = vendor.</summary>
    public string Kind { get; set; } = "C";
    public string No { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Phone { get; set; }
    public bool Blocked { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>An upload of BC open ledger entries. The latest upload per kind is the current picture of open invoices.</summary>
public sealed class LedgerUpload
{
    public int Id { get; set; }
    public string Kind { get; set; } = "C";
    public string FileName { get; set; } = "";
    public int UploadedById { get; set; }
    public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Rows { get; set; }
    public decimal Total { get; set; }
    public string Sha256 { get; set; } = "";
}

/// <summary>An open customer or vendor ledger entry from the latest upload of its kind.</summary>
public sealed class OpenEntry
{
    public long Id { get; set; }
    public int UploadId { get; set; }
    public string Kind { get; set; } = "C";
    public int? EntryNo { get; set; }
    public string PartyNo { get; set; } = "";
    public DateOnly PostingDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public string DocType { get; set; } = "";
    public string DocNo { get; set; } = "";
    public string? ExternalDocNo { get; set; }
    public string? Description { get; set; }
    public string Currency { get; set; } = "";
    public decimal Amount { get; set; }
    public decimal Remaining { get; set; }
}

/// <summary>A payer (phone / typed reference / name) linked to a customer or vendor, learned when the accountant confirms a line.</summary>
public sealed class PayerLink
{
    public int Id { get; set; }
    public string Kind { get; set; } = "C";
    public string Key { get; set; } = "";
    public string PartyNo { get; set; } = "";
    public int ById { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public enum DayStatus { Open, Finalised }

/// <summary>
/// The accountant's daily statement for one bank account and one date: every line of that day is allocated (to a
/// customer, a vendor, a G/L account, petty cash) or excluded with a reason, then the day is finalised and exported.
/// </summary>
public sealed class DayStatement
{
    public int Id { get; set; }
    /// <summary>e.g. DS-COOP-COLL-261207.</summary>
    public string No { get; set; } = "";
    public string BankAccountId { get; set; } = "";
    public DateOnly Date { get; set; }
    public DayStatus Status { get; set; }
    public int PreparerId { get; set; }
    /// <summary>Foreign-currency accounts: KES per 1 unit, for Amount (LCY) on the journal. Blank lets BC use its own rate.</summary>
    public decimal? ExchangeRate { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinalisedAt { get; set; }
    public int? FinalisedById { get; set; }
}

/// <summary>What a bank line (or part of it) is.</summary>
public enum AllocKind
{
    /// <summary>Customer receipt (applied to invoices or on account).</summary>
    Customer,
    /// <summary>Supplier payment (applied to vendor invoices or on account).</summary>
    Vendor,
    /// <summary>Straight to a G/L account (bank charges, interest, transfers between own accounts…).</summary>
    GlAccount,
    /// <summary>Cash withdrawn into petty cash (top-up): debit petty cash, credit the bank.</summary>
    PettyCashTopUp,
    /// <summary>Not exported (e.g. a reversal pair, a line already posted in BC); a reason is required.</summary>
    Excluded
}

/// <summary>An allocation of part or all of a bank line on a day statement. A line's allocations may not exceed it.</summary>
public sealed class Allocation
{
    public long Id { get; set; }
    public int DayId { get; set; }
    public long LineId { get; set; }
    public AllocKind Kind { get; set; }
    /// <summary>Customer or vendor no., or the G/L account no.</summary>
    public string? AccountNo { get; set; }
    public decimal Amount { get; set; }
    /// <summary>JSON list of {docType, docNo, amount} applied (customer / vendor only).</summary>
    public string? AppliesJson { get; set; }
    public string? Note { get; set; }
    /// <summary>How the party was found (PartyNo, InvoiceNo, LearnedPayer, PayerName, Manual).</summary>
    public string? Basis { get; set; }
    public int ById { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public int? ExportId { get; set; }
}

/// <summary>A cheque received from a customer. Post-dated cheques are reminded on their date; banked; cleared or bounced.</summary>
public sealed class Cheque
{
    public int Id { get; set; }
    public string CustomerNo { get; set; } = "";
    public string Drawer { get; set; } = "";
    public string DraweeBank { get; set; } = "";
    public string ChequeNo { get; set; } = "";
    /// <summary>The date on the cheque (later than ReceivedOn for a post-dated cheque).</summary>
    public DateOnly ChequeDate { get; set; }
    public DateOnly ReceivedOn { get; set; }
    public decimal Amount { get; set; }
    /// <summary>Invoices the customer says it pays (free text).</summary>
    public string? ForInvoices { get; set; }
    /// <summary>Received → Banked → Cleared / Bounced; Returned (given back to the customer) or Cancelled.</summary>
    public string Status { get; set; } = "Received";
    public string? BankAccountId { get; set; }
    public DateOnly? BankedOn { get; set; }
    public DateOnly? ClearedOn { get; set; }
    public DateOnly? BouncedOn { get; set; }
    /// <summary>The statement line the cheque cleared on (when found).</summary>
    public long? LineId { get; set; }
    public string? Note { get; set; }
    public int CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int? StatusById { get; set; }
    public DateTimeOffset? StatusAt { get; set; }
}

/// <summary>Petty cash book entry.</summary>
public enum PettyKind
{
    /// <summary>Cash received from a customer (Cash Receipt Journal: customer vs petty cash, applied to invoices).</summary>
    Receipt,
    /// <summary>A payment voucher: expense to a G/L account or a payment to a vendor (General Journal vs petty cash).</summary>
    Payment,
    /// <summary>Top-up from the bank (recorded here; the bank side is the bank line allocated as a petty cash top-up).</summary>
    TopUp,
    /// <summary>Cash banked from petty cash into a bank account.</summary>
    Banking,
    /// <summary>Count difference (over / short) after a cash count, to a G/L account.</summary>
    CountAdjustment
}

public sealed class PettyCashEntry
{
    public int Id { get; set; }
    /// <summary>PC-yymmdd-NN (vouchers and receipts).</summary>
    public string No { get; set; } = "";
    public DateOnly Date { get; set; }
    public PettyKind Kind { get; set; }
    /// <summary>Signed: positive = cash in (receipt, top-up, count over), negative = cash out (payment, banking, count short).</summary>
    public decimal Amount { get; set; }
    /// <summary>Who was paid or who paid.</summary>
    public string Party { get; set; } = "";
    /// <summary>G/L Account, Vendor, Customer or Bank Account.</summary>
    public string AccountType { get; set; } = "G/L Account";
    public string? AccountNo { get; set; }
    public string Description { get; set; } = "";
    /// <summary>JSON list of {docType, docNo, amount} (customer receipt / vendor payment).</summary>
    public string? AppliesJson { get; set; }
    /// <summary>Receipt / eTIMS invoice no. on the supplier's document.</summary>
    public string? ReceiptNo { get; set; }
    public bool VatIncluded { get; set; }
    public decimal? WithholdingTax { get; set; }
    public string? ExpenseCategory { get; set; }
    /// <summary>Photo or PDF of the receipt.</summary>
    public byte[]? Attachment { get; set; }
    public string? AttachmentName { get; set; }
    public string? AttachmentType { get; set; }
    public bool Voided { get; set; }
    public string? VoidReason { get; set; }
    public int ById { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public int? ExportId { get; set; }
}

/// <summary>A cash count of the petty cash box.</summary>
public sealed class CashCount
{
    public int Id { get; set; }
    public DateOnly Date { get; set; }
    public decimal BookBalance { get; set; }
    public decimal Counted { get; set; }
    /// <summary>JSON {denomination: pieces}.</summary>
    public string? DenominationsJson { get; set; }
    public string? Reason { get; set; }
    public int ById { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Expense category for petty cash vouchers → BC G/L account.</summary>
public sealed class ExpenseCategory
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string GlAccount { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}

/// <summary>A BC journal file downloaded from the portal. Exported items carry its id, so nothing is exported twice.</summary>
public sealed class ExportBatch
{
    public int Id { get; set; }
    /// <summary>CASHRECEIPT, PAYMENT, GENERAL.</summary>
    public string Journal { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Source { get; set; } = "";
    public int Lines { get; set; }
    public decimal Total { get; set; }
    public int ById { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Cancelled exports (e.g. the BC import failed) release their items for a new export.</summary>
    public bool Cancelled { get; set; }
    public string? CancelReason { get; set; }
}

public sealed class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class AuditLog
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public int? UserId { get; set; }
    public string Action { get; set; } = "";
    public string Entity { get; set; } = "";
    public string? EntityId { get; set; }
    public string? Detail { get; set; }
}
