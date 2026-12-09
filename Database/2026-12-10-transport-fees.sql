/* =====================================================================
   ClassKendra — transport fee models and sibling discount on several fees (10 Dec 2026)
   Run once, AFTER 2026-11-20-undo-and-offline.sql (SSMS → ClassKendra → Execute). Safe to run again.

   1. FeeHeads.IsTransport       the school's transport fee (at most one per centre; always optional and monthly).
   2. TransportFeePlans          how transport is priced, from a month on: Flat (per-class amounts, as before)
                                 or DistanceSlab (km slabs below). The plan for a month = latest EffectiveFrom <= month.
   3. TransportSlabs             km slabs of a DistanceSlab plan: FromKm up to (not including) ToKm; ToKm NULL = "and above".
   4. StudentTransport           when each student uses transport (start, end) and how far they live (km).
   5. FeeDues.TransportKm / TransportSlab / TransportDays
                                 what a transport bill was priced on (km, "3–7 km", days when only part of the month).
   6. SiblingDiscountFeeHeads    the fees the sibling discount applies to (no rows = every fee).

   Existing data:
   - A school's monthly optional fee called "Transport" (when it has exactly one) becomes its transport fee.
     Otherwise the owner marks one in fee setup.
   - Every such school gets a Flat plan from the start of its current session: it keeps charging exactly as before.
   - Students ticked for that fee get a transport period from the 1st of this month (or their joining date if later),
     so no earlier month is ever billed again.
   - The sibling discount's single fee (FeeSettings.SiblingDiscountHeadId) is copied to SiblingDiscountFeeHeads.
   ===================================================================== */

SET XACT_ABORT ON;
BEGIN TRAN;

/* ---------- 1. Transport fee ---------- */
IF COL_LENGTH('dbo.FeeHeads', 'IsTransport') IS NULL
    ALTER TABLE dbo.FeeHeads ADD IsTransport BIT NOT NULL
        CONSTRAINT DF_FeeHeads_IsTransport DEFAULT 0;

/* ---------- 2. Transport fee plans ---------- */
IF OBJECT_ID('dbo.TransportFeePlans') IS NULL
    CREATE TABLE dbo.TransportFeePlans (
        Id            UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_TransportFeePlans_Id DEFAULT NEWSEQUENTIALID(),
        TenantId      UNIQUEIDENTIFIER NOT NULL,
        Model         VARCHAR(15)      NOT NULL,      -- Flat | DistanceSlab (Route later)
        EffectiveFrom DATE             NOT NULL,      -- always the 1st of a month
        ByUserId      UNIQUEIDENTIFIER NULL,
        ByName        NVARCHAR(100)    NOT NULL CONSTRAINT DF_TransportFeePlans_ByName DEFAULT N'',
        CreatedAt     DATETIME2(0)     NOT NULL CONSTRAINT DF_TransportFeePlans_CreatedAt DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_TransportFeePlans PRIMARY KEY (Id),
        CONSTRAINT FK_TransportFeePlans_Tenant FOREIGN KEY (TenantId) REFERENCES dbo.Tenants (Id),
        CONSTRAINT CK_TransportFeePlans_Model CHECK (Model IN ('Flat', 'DistanceSlab')),
        CONSTRAINT CK_TransportFeePlans_FirstOfMonth CHECK (DAY(EffectiveFrom) = 1)
    );

/* ---------- 3. Slabs ---------- */
IF OBJECT_ID('dbo.TransportSlabs') IS NULL
    CREATE TABLE dbo.TransportSlabs (
        Id            UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_TransportSlabs_Id DEFAULT NEWSEQUENTIALID(),
        PlanId        UNIQUEIDENTIFIER NOT NULL,
        FromKm        DECIMAL(5,1)     NOT NULL,
        ToKm          DECIMAL(5,1)     NULL,
        MonthlyAmount INT              NOT NULL,
        CONSTRAINT PK_TransportSlabs PRIMARY KEY (Id),
        CONSTRAINT FK_TransportSlabs_Plan FOREIGN KEY (PlanId) REFERENCES dbo.TransportFeePlans (Id) ON DELETE CASCADE,
        CONSTRAINT CK_TransportSlabs_Range CHECK (FromKm >= 0 AND (ToKm IS NULL OR ToKm > FromKm)),
        CONSTRAINT CK_TransportSlabs_Amount CHECK (MonthlyAmount > 0)
    );

/* ---------- 4. Student transport periods ---------- */
IF OBJECT_ID('dbo.StudentTransport') IS NULL
    CREATE TABLE dbo.StudentTransport (
        Id          UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_StudentTransport_Id DEFAULT NEWSEQUENTIALID(),
        TenantId    UNIQUEIDENTIFIER NOT NULL,
        StudentId   UNIQUEIDENTIFIER NOT NULL,
        StartDate   DATE             NOT NULL,
        EndDate     DATE             NULL,
        DistanceKm  DECIMAL(5,1)     NULL,
        ByUserId    UNIQUEIDENTIFIER NULL,
        ByName      NVARCHAR(100)    NOT NULL CONSTRAINT DF_StudentTransport_ByName DEFAULT N'',
        CreatedAt   DATETIME2(0)     NOT NULL CONSTRAINT DF_StudentTransport_CreatedAt DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_StudentTransport PRIMARY KEY (Id),
        CONSTRAINT FK_StudentTransport_Tenant FOREIGN KEY (TenantId) REFERENCES dbo.Tenants (Id),
        CONSTRAINT FK_StudentTransport_Student FOREIGN KEY (StudentId) REFERENCES dbo.Students (Id),
        CONSTRAINT CK_StudentTransport_Dates CHECK (EndDate IS NULL OR EndDate >= StartDate),
        CONSTRAINT CK_StudentTransport_Km CHECK (DistanceKm IS NULL OR DistanceKm >= 0)
    );

/* ---------- 5. What a transport bill was priced on ---------- */
IF COL_LENGTH('dbo.FeeDues', 'TransportKm') IS NULL
    ALTER TABLE dbo.FeeDues ADD TransportKm DECIMAL(5,1) NULL;
IF COL_LENGTH('dbo.FeeDues', 'TransportSlab') IS NULL
    ALTER TABLE dbo.FeeDues ADD TransportSlab NVARCHAR(30) NULL;
IF COL_LENGTH('dbo.FeeDues', 'TransportDays') IS NULL
    ALTER TABLE dbo.FeeDues ADD TransportDays TINYINT NULL;

/* ---------- 6. Sibling discount on several fees ---------- */
IF OBJECT_ID('dbo.SiblingDiscountFeeHeads') IS NULL
    CREATE TABLE dbo.SiblingDiscountFeeHeads (
        TenantId  UNIQUEIDENTIFIER NOT NULL,
        FeeHeadId UNIQUEIDENTIFIER NOT NULL,
        CONSTRAINT PK_SiblingDiscountFeeHeads PRIMARY KEY (TenantId, FeeHeadId),
        CONSTRAINT FK_SiblingDiscountFeeHeads_Tenant FOREIGN KEY (TenantId) REFERENCES dbo.Tenants (Id),
        CONSTRAINT FK_SiblingDiscountFeeHeads_FeeHead FOREIGN KEY (FeeHeadId) REFERENCES dbo.FeeHeads (Id)
    );

COMMIT;
GO

/* ---------- Indexes ---------- */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_FeeHeads_Transport')
    CREATE UNIQUE INDEX UX_FeeHeads_Transport ON dbo.FeeHeads (TenantId)
        WHERE IsTransport = 1 AND IsDeleted = 0;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_TransportFeePlans_Tenant_From')
    CREATE UNIQUE INDEX UX_TransportFeePlans_Tenant_From ON dbo.TransportFeePlans (TenantId, EffectiveFrom);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TransportSlabs_Plan')
    CREATE INDEX IX_TransportSlabs_Plan ON dbo.TransportSlabs (PlanId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentTransport_Student')
    CREATE INDEX IX_StudentTransport_Student ON dbo.StudentTransport (StudentId, StartDate);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StudentTransport_Tenant')
    CREATE INDEX IX_StudentTransport_Tenant ON dbo.StudentTransport (TenantId);
GO

/* ---------- Existing data ---------- */
SET XACT_ABORT ON;
BEGIN TRAN;

DECLARE @today DATE = CAST(SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'India Standard Time' AS DATE);
DECLARE @thisMonth DATE = DATEFROMPARTS(YEAR(@today), MONTH(@today), 1);

/* The transport fee: a school's only optional, live fee called "Transport". */
UPDATE h SET IsTransport = 1
FROM dbo.FeeHeads h
JOIN dbo.Tenants t ON t.Id = h.TenantId AND t.InstitutionType = 'School'
WHERE h.IsDeleted = 0 AND h.IsOptional = 1 AND h.Kind IS NULL AND h.IsAdmissionFee = 0
  AND h.Frequency = 'Monthly'   -- a quarterly/yearly transport fee is left for the owner to switch over
  AND LTRIM(RTRIM(LOWER(h.Name))) = 'transport'
  AND NOT EXISTS (SELECT 1 FROM dbo.FeeHeads x WHERE x.TenantId = h.TenantId AND x.IsTransport = 1 AND x.IsDeleted = 0)
  AND (SELECT COUNT(*) FROM dbo.FeeHeads y
       WHERE y.TenantId = h.TenantId AND y.IsDeleted = 0 AND y.IsOptional = 1 AND y.Kind IS NULL
         AND LTRIM(RTRIM(LOWER(y.Name))) = 'transport') = 1;

/* A Flat plan from the start of the current session (prices exactly as before). */
INSERT dbo.TransportFeePlans (TenantId, Model, EffectiveFrom, ByName)
SELECT h.TenantId, 'Flat',
       DATEFROMPARTS(CASE WHEN MONTH(@today) >= ISNULL(fs.SessionStartMonth, 4) THEN YEAR(@today) ELSE YEAR(@today) - 1 END,
                     ISNULL(fs.SessionStartMonth, 4), 1),
       N'ClassKendra'
FROM dbo.FeeHeads h
LEFT JOIN dbo.FeeSettings fs ON fs.TenantId = h.TenantId
WHERE h.IsTransport = 1 AND h.IsDeleted = 0
  AND NOT EXISTS (SELECT 1 FROM dbo.TransportFeePlans p WHERE p.TenantId = h.TenantId);

/* Students ticked for transport: a period from this month (or their joining date, if later). */
INSERT dbo.StudentTransport (TenantId, StudentId, StartDate, ByName)
SELECT s.TenantId, s.Id,
       CASE WHEN s.JoinedOn > @thisMonth THEN s.JoinedOn ELSE @thisMonth END,
       N'ClassKendra'
FROM dbo.StudentOptionalFeeHeads o
JOIN dbo.FeeHeads h ON h.Id = o.FeeHeadId AND h.IsTransport = 1 AND h.IsDeleted = 0
JOIN dbo.Students s ON s.Id = o.StudentId AND s.IsActive = 1
WHERE NOT EXISTS (SELECT 1 FROM dbo.StudentTransport st WHERE st.StudentId = s.Id);

/* Sibling discount: the one fee it was limited to. */
INSERT dbo.SiblingDiscountFeeHeads (TenantId, FeeHeadId)
SELECT fs.TenantId, fs.SiblingDiscountHeadId
FROM dbo.FeeSettings fs
WHERE fs.SiblingDiscountHeadId IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM dbo.SiblingDiscountFeeHeads x WHERE x.TenantId = fs.TenantId);

COMMIT;
GO
