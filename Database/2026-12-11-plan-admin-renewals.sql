/* =====================================================================
   ClassKendra — Admin screen for plans, and plan-ending reminders (11 Dec 2026)
   Run once, AFTER 2026-12-10-transport-fees.sql (SSMS → ClassKendra → Execute). Safe to run again.
   Run it BEFORE deploying the new API.

   1. Subscriptions.PaidVia   how a plan was paid: Razorpay (the app), or set on the Admin screen:
                              Cash, Bank, UPI, Cheque, Free. Existing paid rows become 'Razorpay'.
   2. Subscriptions.Note      the admin's note ("NEFT ref 1234").
   3. Messages.Type           adds 'PlanRenewal' (WhatsApp to the owner 7 and 1 days before the plan or trial ends).
   ===================================================================== */

SET XACT_ABORT ON;
BEGIN TRAN;

IF COL_LENGTH('dbo.Subscriptions', 'PaidVia') IS NULL
    ALTER TABLE dbo.Subscriptions ADD PaidVia VARCHAR(10) NULL;
IF COL_LENGTH('dbo.Subscriptions', 'Note') IS NULL
    ALTER TABLE dbo.Subscriptions ADD Note NVARCHAR(200) NULL;

COMMIT;
GO

UPDATE dbo.Subscriptions SET PaidVia = 'Razorpay'
 WHERE PaidVia IS NULL AND RazorpaySubscriptionId IS NOT NULL;

IF OBJECT_ID('dbo.CK_Subscriptions_PaidVia') IS NULL
    ALTER TABLE dbo.Subscriptions WITH CHECK ADD CONSTRAINT CK_Subscriptions_PaidVia
        CHECK (PaidVia IS NULL OR PaidVia IN ('Razorpay', 'Cash', 'Bank', 'UPI', 'Cheque', 'Free'));
GO

/* Messages.Type: if a CHECK constraint limits the types, add 'PlanRenewal' to it */
DECLARE @ck SYSNAME, @sql NVARCHAR(400);
SELECT TOP 1 @ck = cc.name
FROM sys.check_constraints cc
JOIN sys.columns c ON c.object_id = cc.parent_object_id AND c.column_id = cc.parent_column_id
WHERE cc.parent_object_id = OBJECT_ID('dbo.Messages') AND c.name = 'Type'
  AND cc.definition NOT LIKE '%PlanRenewal%';
IF @ck IS NOT NULL
BEGIN
    SET @sql = N'ALTER TABLE dbo.Messages DROP CONSTRAINT ' + QUOTENAME(@ck);
    EXEC (@sql);
    ALTER TABLE dbo.Messages WITH CHECK ADD CONSTRAINT CK_Messages_Type
        CHECK ([Type] IN ('FeeReminder', 'AbsentAlert', 'Receipt', 'StaffInvite', 'Admission', 'LeaveRequest', 'LeaveAnswer',
                          'PlanRenewal'));
END
GO

/* Check */
SELECT COL_LENGTH('dbo.Subscriptions', 'PaidVia') AS PaidVia, COL_LENGTH('dbo.Subscriptions', 'Note') AS Note;
SELECT name, definition FROM sys.check_constraints WHERE name IN ('CK_Messages_Type', 'CK_Subscriptions_PaidVia');
