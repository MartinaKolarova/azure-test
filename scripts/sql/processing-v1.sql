-- APPLICATION DB: not applied. Isolated Azure SQL test reported PASS 2026-11-26.
-- Adds one nullable key and one UNIQUE filtered index. No new tables/grants.
-- Stop old writers and review schema/triggers before an approved migration.
-- Existing rows (including duplicates) keep NULL keys; never backfill by filename.
-- Do not roll back unrelated work in an already open DBeaver transaction.
IF @@TRANCOUNT<>0
BEGIN
    RAISERROR('Run migration in a separate session with no open transaction.',16,1);
    RETURN;
END;
SET XACT_ABORT ON;
-- Required SET options for creation of filtered indexes.
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @lock int;
    EXEC @lock=sys.sp_getapplock @Resource='candidate-processing-key-migration',
        @LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @lock<0 THROW 51000, 'Migration lock unavailable.', 1;
    IF OBJECT_ID('dbo.candidates','U') IS NULL
        THROW 51000, 'Expected dbo.candidates; inspect schema.', 1;
    IF OBJECT_ID('dbo.ProcessingJobs','U') IS NOT NULL
        OR OBJECT_ID('dbo.ProcessingSchemaVersion','U') IS NOT NULL
        OR COL_LENGTH('dbo.candidates','processing_job_id') IS NOT NULL
        THROW 51000, 'Earlier ledger schema detected; review separately, do not drop data.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.candidates')
        AND name='candidate_id' AND TYPE_NAME(system_type_id)='int' AND is_identity=1)
        THROW 51000, 'Expected int identity candidate_id.', 1;
    IF EXISTS (
        SELECT 1 FROM (VALUES ('cv_file_name',255),('ocr_text',4000),
            ('full_name',80),('email',254),('phone',64),('status',20)) req(name,chars)
        LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.candidates') AND c.name=req.name
        WHERE c.column_id IS NULL OR TYPE_NAME(c.system_type_id)<>'nvarchar' OR c.is_computed=1
           OR (c.max_length<>-1 AND c.max_length/2<req.chars)
    )
        THROW 51000, 'Candidate Unicode text columns require schema review.', 1;
    IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.candidates')
        AND name IN ('full_name','email','phone') AND is_nullable=0)
        THROW 51000, 'Missing contacts must be nullable.', 1;
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.candidates')
        AND name='created_at' AND TYPE_NAME(system_type_id) IN ('datetime','datetime2')
        AND is_computed=0)
        THROW 51000, 'Expected writable created_at datetime/datetime2.', 1;

    IF COL_LENGTH('dbo.candidates','processing_key') IS NOT NULL
    BEGIN
        -- Rerun only accepts the exact installed shape, not a partial migration.
        IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.candidates')
            AND name='processing_key' AND TYPE_NAME(system_type_id)='char'
            AND max_length=64 AND is_nullable=1 AND is_computed=0
            AND collation_name='Latin1_General_100_BIN2')
            THROW 51000, 'Incompatible processing_key; inspect manually.', 1;
        IF NOT EXISTS (
            SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.candidates')
              AND i.name='UX_candidates_processing_key' AND i.type=2
              AND i.is_unique=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.has_filter=1
              AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(i.filter_definition,
                  '(',''),')',''),'[',''),']',''),' ','')='processing_keyISNOTNULL'
              AND (SELECT COUNT(*) FROM sys.index_columns ic
                   WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0)=1
              AND EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c
                   ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                   WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id
                     AND ic.key_ordinal=1 AND c.name='processing_key')
        )
            THROW 51000, 'Missing or incompatible unique key index; inspect manually.', 1;
    END
    ELSE
    BEGIN
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.candidates')
            AND name='UX_candidates_processing_key')
            THROW 51000, 'Conflicting index name; inspect manually.', 1;
        ALTER TABLE dbo.candidates ADD processing_key char(64) COLLATE Latin1_General_100_BIN2 NULL;
        -- Compile this statement after the added column is visible.
        EXEC sys.sp_executesql N'CREATE UNIQUE INDEX UX_candidates_processing_key
            ON dbo.candidates(processing_key) WHERE processing_key IS NOT NULL;';
    END;
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
