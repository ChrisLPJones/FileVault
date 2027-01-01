------------------------------------------------------------
-- CREATE DATABASE IF IT DOESN'T EXIST
------------------------------------------------------------
IF NOT EXISTS (SELECT *
FROM sys.databases
WHERE name = 'SecureVaultDb')
BEGIN
    CREATE DATABASE SecureVaultDb;
    PRINT 'Database "SecureVaultDb" created.';
END
ELSE
BEGIN
    PRINT 'Database "SecureVaultDb" already exists.';
END
GO

-- Daily full backups are the restore points (docs/DEPLOYMENT.md, "Backups"), so no transaction-log
-- backups: SIMPLE keeps the log from growing without bound. Only touches a database that isn't SIMPLE yet.
IF EXISTS (SELECT *
FROM sys.databases
WHERE name = 'SecureVaultDb' AND recovery_model_desc <> 'SIMPLE')
BEGIN
    ALTER DATABASE SecureVaultDb SET RECOVERY SIMPLE;
    PRINT 'Database "SecureVaultDb" set to SIMPLE recovery.';
END
GO

USE SecureVaultDb;
GO

------------------------------------------------------------
-- USERS TABLE
------------------------------------------------------------
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'Users')
BEGIN
    CREATE TABLE Users
    (
        Id UNIQUEIDENTIFIER PRIMARY KEY DEFAULT NEWID(),
        FirstName NVARCHAR(50) NOT NULL,
        LastName NVARCHAR(50) NOT NULL,
        Email NVARCHAR(100) UNIQUE NOT NULL,
        PasswordHash NVARCHAR(255) NOT NULL,
        CreatedAt DATETIME DEFAULT GETUTCDATE(),
        LastLogin DATETIME,
        Role NVARCHAR(20) DEFAULT 'user'
    );
    PRINT 'Table "Users" created.';
END
ELSE
BEGIN
    PRINT 'Table "Users" already exists.';
END
GO

------------------------------------------------------------
-- FILES TABLE
------------------------------------------------------------
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'Files')
BEGIN
    CREATE TABLE Files
    (
        Id INT IDENTITY(1,1) NOT NULL,
        FileName NVARCHAR(255) NOT NULL,
        IsDirectory BIT NOT NULL,
        FilePath NVARCHAR(MAX) NULL,
        UpdatedAt DATETIME DEFAULT GETUTCDATE(),
        CreatedAt DATETIME NULL CONSTRAINT DF_Files_CreatedAt DEFAULT GETUTCDATE(),
        GUID NVARCHAR(100) NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        Size BIGINT NOT NULL,
        ParentId NVARCHAR(100) NULL,
        MimeType NVARCHAR(255) NULL,
        CONSTRAINT PK_Files PRIMARY KEY CLUSTERED (Id ASC),
        CONSTRAINT UQ_Files_GUID UNIQUE NONCLUSTERED (GUID ASC),
        CONSTRAINT FK_Files_Users FOREIGN KEY (UserId) REFERENCES Users(Id)
    );
    PRINT 'Table "Files" created.';
END
ELSE
BEGIN
    PRINT 'Table "Files" already exists.';
END
GO

-- Note: there is deliberately no self-referencing foreign key on ParentId.
-- SQL Server rejects ON DELETE CASCADE on a self-reference (error 1785), and a
-- plain FK would block deleting a folder before its children. The
-- TR_Files_RecursiveDelete trigger below removes descendants instead.


------------------------------------------------------------
-- ENCRYPTION KEY COLUMN (added to existing databases too)
------------------------------------------------------------
-- Per-file data key, encrypted with the API's master key. NULL for folders
-- and for files stored before encryption was added.
IF COL_LENGTH('Files', 'WrappedKey') IS NULL
BEGIN
    ALTER TABLE Files ADD WrappedKey NVARCHAR(200) NULL;
    PRINT 'Column "Files.WrappedKey" added.';
END
GO

------------------------------------------------------------
-- FILES INDEXES (added to existing databases too)
------------------------------------------------------------
-- Listing a user's files, summing their storage and checking names in a folder
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Files_UserId_ParentId' AND object_id = OBJECT_ID('Files'))
BEGIN
    CREATE INDEX IX_Files_UserId_ParentId ON Files (UserId, ParentId) INCLUDE (FileName, IsDirectory, Size);
    PRINT 'Index "IX_Files_UserId_ParentId" created.';
END

-- Walking folder trees (recursive queries and the delete trigger)
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Files_ParentId' AND object_id = OBJECT_ID('Files'))
BEGIN
    CREATE INDEX IX_Files_ParentId ON Files (ParentId);
    PRINT 'Index "IX_Files_ParentId" created.';
END
GO

------------------------------------------------------------
-- FIRST/LAST NAME REPLACE USERNAME (migrates existing databases too)
------------------------------------------------------------
IF COL_LENGTH('Users', 'FirstName') IS NULL
BEGIN
    ALTER TABLE Users ADD FirstName NVARCHAR(50) NULL, LastName NVARCHAR(50) NULL;
    PRINT 'Columns "Users.FirstName/LastName" added.';
END
GO

IF COL_LENGTH('Users', 'Username') IS NOT NULL
BEGIN
    -- Existing accounts keep their old username as the first name
    EXEC('UPDATE Users SET FirstName = LEFT(Username, 50), LastName = '''' WHERE FirstName IS NULL');

    -- Drop the unique constraint on Username, then the column
    DECLARE @drop NVARCHAR(MAX) = N'';
    SELECT @drop += N'ALTER TABLE Users DROP CONSTRAINT ' + QUOTENAME(kc.name) + N';'
    FROM sys.key_constraints kc
    JOIN sys.index_columns ic ON ic.object_id = kc.parent_object_id AND ic.index_id = kc.unique_index_id
    JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
    WHERE kc.parent_object_id = OBJECT_ID('Users') AND c.name = 'Username' AND kc.type = 'UQ';
    EXEC sp_executesql @drop;
    ALTER TABLE Users DROP COLUMN Username;
    PRINT 'Column "Users.Username" removed.';
END

IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'FirstName' AND is_nullable = 1)
BEGIN
    EXEC('ALTER TABLE Users ALTER COLUMN FirstName NVARCHAR(50) NOT NULL');
    EXEC('ALTER TABLE Users ALTER COLUMN LastName NVARCHAR(50) NOT NULL');
END
GO

------------------------------------------------------------
-- STORAGE QUOTA COLUMN (added to existing databases too)
------------------------------------------------------------
-- Per-user storage limit in bytes. NULL = the API's Storage:DefaultQuotaBytes.
IF COL_LENGTH('Users', 'StorageQuota') IS NULL
BEGIN
    ALTER TABLE Users ADD StorageQuota BIGINT NULL;
    PRINT 'Column "Users.StorageQuota" added.';
END
GO

------------------------------------------------------------
-- AVATAR COLUMNS (added to existing databases too)
------------------------------------------------------------
-- The image is stored encrypted on disk (StorageRoot/avatars/<UserId>);
-- these columns hold its wrapped key, size, type and when it last changed.
IF COL_LENGTH('Users', 'AvatarWrappedKey') IS NULL
BEGIN
    ALTER TABLE Users ADD
        AvatarWrappedKey NVARCHAR(200) NULL,
        AvatarSize BIGINT NULL,
        AvatarMimeType NVARCHAR(50) NULL,
        AvatarUpdatedAt DATETIME2 NULL;
    PRINT 'Avatar columns added to "Users".';
END
GO

------------------------------------------------------------
-- FILE CREATED DATE (added to existing databases too)
------------------------------------------------------------
IF COL_LENGTH('Files', 'CreatedAt') IS NULL
BEGIN
    ALTER TABLE Files ADD CreatedAt DATETIME NULL CONSTRAINT DF_Files_CreatedAt DEFAULT GETUTCDATE();
    PRINT 'CreatedAt column added to "Files".';
END
GO

-- Items from before the column existed: the closest known date is when they last changed
UPDATE Files SET CreatedAt = UpdatedAt WHERE CreatedAt IS NULL;
GO

------------------------------------------------------------
-- TIMESTAMPS IN UTC (existing databases too)
------------------------------------------------------------
-- The API treats every stored time as UTC. These columns used to default to GETDATE(), the
-- database server's local time (UTC in the Docker image, so values already stored there are
-- right). Switch any that still do to GETUTCDATE().
DECLARE @fixes TABLE (TableName SYSNAME, ColumnName SYSNAME);
INSERT INTO @fixes VALUES ('Users', 'CreatedAt'), ('Files', 'UpdatedAt'), ('Files', 'CreatedAt');

DECLARE @table SYSNAME, @column SYSNAME, @constraint SYSNAME, @sql NVARCHAR(MAX);
DECLARE localDefaults CURSOR LOCAL FAST_FORWARD FOR
    SELECT f.TableName, f.ColumnName, dc.name
    FROM @fixes f
    INNER JOIN sys.columns c ON c.object_id = OBJECT_ID(f.TableName) AND c.name = f.ColumnName
    INNER JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
    WHERE dc.definition = '(getdate())';

OPEN localDefaults;
FETCH NEXT FROM localDefaults INTO @table, @column, @constraint;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'ALTER TABLE ' + QUOTENAME(@table) + N' DROP CONSTRAINT ' + QUOTENAME(@constraint) + N'; '
        + N'ALTER TABLE ' + QUOTENAME(@table) + N' ADD CONSTRAINT ' + QUOTENAME(@constraint)
        + N' DEFAULT GETUTCDATE() FOR ' + QUOTENAME(@column) + N';';
    EXEC sp_executesql @sql;
    PRINT 'Default of "' + @table + '.' + @column + '" set to UTC.';
    FETCH NEXT FROM localDefaults INTO @table, @column, @constraint;
END
CLOSE localDefaults;
DEALLOCATE localDefaults;
GO

------------------------------------------------------------
-- REFRESH TOKENS
------------------------------------------------------------
-- Only a SHA-256 hash of each token is stored. Tokens are single-use:
-- each refresh revokes the old one and issues a new one.
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'RefreshTokens')
BEGIN
    CREATE TABLE RefreshTokens
    (
        Id INT IDENTITY(1,1) NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        TokenHash CHAR(64) NOT NULL,
        ExpiresAt DATETIME2 NOT NULL,
        CreatedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        RevokedAt DATETIME2 NULL,
        CONSTRAINT PK_RefreshTokens PRIMARY KEY CLUSTERED (Id ASC),
        CONSTRAINT UQ_RefreshTokens_TokenHash UNIQUE NONCLUSTERED (TokenHash),
        CONSTRAINT FK_RefreshTokens_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_RefreshTokens_UserId ON RefreshTokens (UserId);
    PRINT 'Table "RefreshTokens" created.';
END
ELSE
BEGIN
    PRINT 'Table "RefreshTokens" already exists.';
END
GO

------------------------------------------------------------
-- RECURSIVE DELETE TRIGGER (FULL DEPTH CASCADE)
------------------------------------------------------------
CREATE OR ALTER TRIGGER TR_Files_RecursiveDelete
ON Files
AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Children always belong to the same user, so the search stays within the users whose
    -- rows were deleted (an index seek on UserId, ParentId). The descendants are collected
    -- first and then deleted by Id, so concurrent deletes by different users don't take
    -- update locks on each other's rows and deadlock.
    DECLARE @descendants TABLE (Id INT PRIMARY KEY);

    -- FORCESEEK keeps the plan on that index even when the table is small enough for the
    -- optimiser to prefer a scan, which would read (and wait on) other users' rows.
    ;WITH RecursiveChildren AS (
        SELECT f.Id, f.GUID, f.UserId
        FROM deleted d
        INNER JOIN Files f WITH (FORCESEEK, INDEX (IX_Files_UserId_ParentId))
            ON f.UserId = d.UserId AND f.ParentId = d.GUID

        UNION ALL

        SELECT f2.Id, f2.GUID, f2.UserId
        FROM RecursiveChildren rc
        INNER JOIN Files f2 WITH (FORCESEEK, INDEX (IX_Files_UserId_ParentId))
            ON f2.UserId = rc.UserId AND f2.ParentId = rc.GUID
    )
    INSERT INTO @descendants (Id)
    SELECT DISTINCT Id FROM RecursiveChildren;

    IF EXISTS (SELECT 1 FROM @descendants)
        DELETE FROM Files WHERE Id IN (SELECT Id FROM @descendants);
END
GO

PRINT 'Recursive delete trigger created.';
GO

------------------------------------------------------------
-- IMAGE THUMBNAILS
------------------------------------------------------------
-- One row per image file that has been thumbnailed. The thumbnail itself is
-- stored encrypted on disk (StorageRoot/thumbnails/<file GUID>) and doesn't
-- count towards the quota. WrappedKey NULL means the image couldn't be
-- thumbnailed, so it isn't retried on every request. The API removes a file's
-- row after deleting the file. There's deliberately no ON DELETE CASCADE
-- foreign key or trigger: both deadlocked with concurrent deletes and the
-- recursive delete trigger. A row left behind is harmless (lookups join Files,
-- and GUIDs aren't reused).
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'FileThumbnails')
BEGIN
    CREATE TABLE FileThumbnails
    (
        FileGuid NVARCHAR(100) NOT NULL,
        WrappedKey NVARCHAR(200) NULL,
        Size BIGINT NULL,
        MimeType NVARCHAR(50) NULL,
        CreatedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_FileThumbnails PRIMARY KEY CLUSTERED (FileGuid)
    );
    PRINT 'Table "FileThumbnails" created.';
END
ELSE
BEGIN
    PRINT 'Table "FileThumbnails" already exists.';
END
GO

-- Earlier development versions of this table had a cascading foreign key and a trigger
IF EXISTS (SELECT * FROM sys.foreign_keys WHERE name = 'FK_FileThumbnails_Files')
    ALTER TABLE FileThumbnails DROP CONSTRAINT FK_FileThumbnails_Files;
DROP TRIGGER IF EXISTS TR_Files_DeleteThumbnails;
GO

------------------------------------------------------------
-- FAVOURITES AND RECENT FILES (added to existing databases too)
------------------------------------------------------------
-- Starred items, and when a file was last previewed or downloaded (UTC)
IF COL_LENGTH('Files', 'Favourite') IS NULL
BEGIN
    ALTER TABLE Files ADD Favourite BIT NOT NULL CONSTRAINT DF_Files_Favourite DEFAULT 0;
    PRINT 'Column "Files.Favourite" added.';
END
GO

IF COL_LENGTH('Files', 'LastOpenedAt') IS NULL
BEGIN
    ALTER TABLE Files ADD LastOpenedAt DATETIME2 NULL;
    PRINT 'Column "Files.LastOpenedAt" added.';
END
GO

------------------------------------------------------------
-- ADMINISTRATORS (added to existing databases too)
------------------------------------------------------------
-- Can use the admin page (/admin). Managed in the app (see the migration at the end
-- of this file).
IF COL_LENGTH('Users', 'IsAdmin') IS NULL
BEGIN
    ALTER TABLE Users ADD IsAdmin BIT NOT NULL CONSTRAINT DF_Users_IsAdmin DEFAULT 0;
    PRINT 'Column "Users.IsAdmin" added.';
END
GO

-- Set when the account's email address is changed after sign-up. Opening the confirmation link for a
-- changed address never makes an account the INITIAL_ADMIN_EMAIL administrator (see ConfirmEmailAsync).
IF COL_LENGTH('Users', 'EmailChanged') IS NULL
BEGIN
    ALTER TABLE Users ADD EmailChanged BIT NOT NULL CONSTRAINT DF_Users_EmailChanged DEFAULT 0;
    PRINT 'Column "Users.EmailChanged" added.';
END
GO

------------------------------------------------------------
-- SHARE LINKS
------------------------------------------------------------
-- A public link to one file or folder. Only a SHA-256 hash of the link's
-- token is stored, so the link itself is shown once, when it is created.
-- Optional expiry and BCrypt-hashed password; revoked links keep their row.
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'Shares')
BEGIN
    CREATE TABLE Shares
    (
        Id UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_Shares_Id DEFAULT NEWID(),
        TokenHash CHAR(64) NOT NULL,
        ItemId NVARCHAR(100) NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_Shares_CreatedAt DEFAULT SYSUTCDATETIME(),
        ExpiresAt DATETIME2 NULL,
        RevokedAt DATETIME2 NULL,
        PasswordHash NVARCHAR(255) NULL,
        DownloadCount INT NOT NULL CONSTRAINT DF_Shares_DownloadCount DEFAULT 0,
        CONSTRAINT PK_Shares PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_Shares_TokenHash UNIQUE NONCLUSTERED (TokenHash),
        CONSTRAINT FK_Shares_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_Shares_UserId ON Shares (UserId);
    CREATE INDEX IX_Shares_ItemId ON Shares (ItemId);
    PRINT 'Table "Shares" created.';
END
ELSE
BEGIN
    PRINT 'Table "Shares" already exists.';
END
GO

-- Removing a file or folder removes the links to it and to anything inside it.
-- Runs last, after TR_Files_RecursiveDelete has removed the descendants, and
-- clears every link whose item no longer exists for the affected users.
CREATE OR ALTER TRIGGER TR_Files_DeleteShares
ON Files
AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Find the links first (an index seek on the affected users' rows only), then delete them
    -- by ID, so concurrent deletes by other users never lock each other's links (deadlocks)
    DECLARE @orphans TABLE (Id UNIQUEIDENTIFIER PRIMARY KEY);

    INSERT INTO @orphans (Id)
    SELECT s.Id FROM Shares s WITH (FORCESEEK, INDEX (IX_Shares_UserId))
    WHERE s.UserId IN (SELECT DISTINCT UserId FROM deleted)
      AND NOT EXISTS (SELECT 1 FROM Files f WHERE f.GUID = s.ItemId AND f.UserId = s.UserId);

    IF EXISTS (SELECT 1 FROM @orphans)
        DELETE FROM Shares WHERE Id IN (SELECT Id FROM @orphans);
END
GO

EXEC sp_settriggerorder @triggername = 'TR_Files_DeleteShares', @order = 'Last', @stmttype = 'DELETE';
GO

PRINT 'Share cleanup trigger created.';

------------------------------------------------------------
-- RECYCLE BIN
------------------------------------------------------------
-- Deleting a file or folder only marks it (and everything inside it) as
-- deleted. TrashRootId is the GUID of the item the user deleted, shared by
-- everything that went into the bin with it; the bin lists the rows where
-- TrashRootId = GUID. ParentId and FilePath are kept so items can go back
-- where they came from. Emptying the bin deletes the rows for real (the
-- recursive delete trigger above still removes descendants).
IF COL_LENGTH('Files', 'DeletedAt') IS NULL
BEGIN
    ALTER TABLE Files ADD DeletedAt DATETIME2 NULL, TrashRootId NVARCHAR(100) NULL;
    PRINT 'Columns "Files.DeletedAt/TrashRootId" added.';
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Files_UserId_TrashRootId' AND object_id = OBJECT_ID('Files'))
BEGIN
    -- Not a filtered index: sqlcmd runs this script with QUOTED_IDENTIFIER off, which filtered indexes need on
    CREATE INDEX IX_Files_UserId_TrashRootId ON Files (UserId, TrashRootId);
    PRINT 'Index "IX_Files_UserId_TrashRootId" created.';
END
GO

------------------------------------------------------------
-- EMAIL VERIFICATION AND PASSWORD RESET
------------------------------------------------------------
-- New accounts start unverified; accounts that existed before this column
-- are treated as verified.
IF COL_LENGTH('Users', 'EmailVerified') IS NULL
BEGIN
    ALTER TABLE Users ADD EmailVerified BIT NOT NULL CONSTRAINT DF_Users_EmailVerified DEFAULT 0;
    EXEC('UPDATE Users SET EmailVerified = 1');
    PRINT 'Column "Users.EmailVerified" added (existing accounts marked verified).';
END
GO

-- Single-use links sent by email. Purpose is 'verify-email' (Email is the
-- address being confirmed), 'reset-password', 'change-email' (sent to the new
-- address; Email is that pending address, so the newest unused, unexpired row
-- is the user's pending email change) or 'cancel-email-change' (sent to the
-- old address; Email is the pending address it cancels). Only a SHA-256 hash
-- of each token is stored.
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'AccountTokens')
BEGIN
    CREATE TABLE AccountTokens
    (
        Id INT IDENTITY(1,1) NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        Purpose NVARCHAR(20) NOT NULL,
        TokenHash CHAR(64) NOT NULL,
        Email NVARCHAR(100) NULL,
        ExpiresAt DATETIME2 NOT NULL,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_AccountTokens_CreatedAt DEFAULT SYSUTCDATETIME(),
        UsedAt DATETIME2 NULL,
        CONSTRAINT PK_AccountTokens PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_AccountTokens_TokenHash UNIQUE NONCLUSTERED (TokenHash),
        CONSTRAINT FK_AccountTokens_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_AccountTokens_UserId ON AccountTokens (UserId);
    PRINT 'Table "AccountTokens" created.';
END
ELSE
BEGIN
    PRINT 'Table "AccountTokens" already exists.';
END
GO

-- Finds whether an undo link still reserves an address, without reading other rows
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_AccountTokens_Email' AND object_id = OBJECT_ID('AccountTokens'))
BEGIN
    CREATE INDEX IX_AccountTokens_Email ON AccountTokens (Email) INCLUDE (UserId, Purpose, ExpiresAt, UsedAt);
    PRINT 'Index "IX_AccountTokens_Email" created.';
END
GO

------------------------------------------------------------
-- CHUNKED UPLOADS
------------------------------------------------------------
-- An upload in progress. Its chunks are kept (encrypted with WrappedKey)
-- under StorageRoot/tmp/<UserId>/<Id>/ until the upload is completed,
-- cancelled, or abandoned for 24 hours. CompletingAt is set while it is
-- being assembled so it can't be completed twice.
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'Uploads')
BEGIN
    CREATE TABLE Uploads
    (
        Id UNIQUEIDENTIFIER NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        FileName NVARCHAR(255) NOT NULL,
        Size BIGINT NOT NULL,
        ParentId NVARCHAR(100) NULL,
        MimeType NVARCHAR(255) NULL,
        ChunkSize INT NOT NULL,
        WrappedKey NVARCHAR(200) NOT NULL,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_Uploads_CreatedAt DEFAULT SYSUTCDATETIME(),
        CompletingAt DATETIME2 NULL,
        CONSTRAINT PK_Uploads PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_Uploads_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_Uploads_UserId ON Uploads (UserId);
    PRINT 'Table "Uploads" created.';
END
ELSE
BEGIN
    PRINT 'Table "Uploads" already exists.';
END
GO

------------------------------------------------------------
-- TWO-FACTOR AUTHENTICATION
------------------------------------------------------------
-- TotpSecret is the authenticator secret, encrypted with a key derived from the
-- API's master key. It is set when setup starts and only takes effect once
-- TotpEnabled is 1 (after the user confirms a code). TotpLastStep is the last
-- accepted 30-second time step, so a code can't be used twice.
IF COL_LENGTH('Users', 'TotpSecret') IS NULL
BEGIN
    ALTER TABLE Users ADD
        TotpSecret NVARCHAR(200) NULL,
        TotpEnabled BIT NOT NULL CONSTRAINT DF_Users_TotpEnabled DEFAULT 0,
        TotpLastStep BIGINT NULL;
    PRINT 'Two-factor columns added to "Users".';
END
GO

-- Single-use recovery codes; only a keyed hash of each is stored
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'TotpRecoveryCodes')
BEGIN
    CREATE TABLE TotpRecoveryCodes
    (
        Id INT IDENTITY(1,1) NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        CodeHash CHAR(64) NOT NULL,
        UsedAt DATETIME2 NULL,
        CONSTRAINT PK_TotpRecoveryCodes PRIMARY KEY CLUSTERED (Id ASC),
        CONSTRAINT FK_TotpRecoveryCodes_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_TotpRecoveryCodes_UserId ON TotpRecoveryCodes (UserId);
    PRINT 'Table "TotpRecoveryCodes" created.';
END
GO

-- The second login step: issued after a correct password when 2FA is on.
-- Short-lived, single-use, limited attempts; only a SHA-256 hash is stored.
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'LoginChallenges')
BEGIN
    CREATE TABLE LoginChallenges
    (
        Id INT IDENTITY(1,1) NOT NULL,
        UserId UNIQUEIDENTIFIER NOT NULL,
        TokenHash CHAR(64) NOT NULL,
        ExpiresAt DATETIME2 NOT NULL,
        Attempts INT NOT NULL CONSTRAINT DF_LoginChallenges_Attempts DEFAULT 0,
        UsedAt DATETIME2 NULL,
        CONSTRAINT PK_LoginChallenges PRIMARY KEY CLUSTERED (Id ASC),
        CONSTRAINT UQ_LoginChallenges_TokenHash UNIQUE NONCLUSTERED (TokenHash),
        CONSTRAINT FK_LoginChallenges_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_LoginChallenges_UserId ON LoginChallenges (UserId);
    PRINT 'Table "LoginChallenges" created.';
END
GO

------------------------------------------------------------
-- SHARE LINKS: VIEWABLE LATER
------------------------------------------------------------
-- The link's token and password, encrypted (AES-256-GCM, a key derived from
-- the master key, bound to the share's Id) so the owner can copy the link and
-- see the password again. TokenHash and PasswordHash are still what the
-- public endpoints check. NULL for links created before these columns.
IF COL_LENGTH('Shares', 'TokenCipher') IS NULL
BEGIN
    ALTER TABLE Shares ADD TokenCipher NVARCHAR(200) NULL, PasswordCipher NVARCHAR(400) NULL;
    PRINT 'Columns "Shares.TokenCipher/PasswordCipher" added.';
END
GO

------------------------------------------------------------
-- ACTIVE SESSIONS
------------------------------------------------------------
-- One row per signed-in device. Every refresh token in a rotation chain belongs
-- to the same session; a session is active while it has an unrevoked, unexpired
-- token, so revoking its tokens signs it out.
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'Sessions')
BEGIN
    CREATE TABLE Sessions
    (
        Id UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_Sessions_Id DEFAULT NEWID(),
        UserId UNIQUEIDENTIFIER NOT NULL,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_Sessions_CreatedAt DEFAULT SYSUTCDATETIME(),
        LastUsedAt DATETIME2 NOT NULL CONSTRAINT DF_Sessions_LastUsedAt DEFAULT SYSUTCDATETIME(),
        Device NVARCHAR(100) NOT NULL,
        IpAddress NVARCHAR(45) NULL,
        CONSTRAINT PK_Sessions PRIMARY KEY CLUSTERED (Id ASC),
        CONSTRAINT FK_Sessions_Users FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
    );
    CREATE INDEX IX_Sessions_UserId ON Sessions (UserId);
    PRINT 'Table "Sessions" created.';
END
GO

-- The session a refresh token belongs to. NULL for tokens issued before sessions
-- existed; those start a session the next time they're used. (No foreign key:
-- Users already cascades to both tables, and SQL Server allows only one cascade path.)
IF COL_LENGTH('RefreshTokens', 'SessionId') IS NULL
BEGIN
    ALTER TABLE RefreshTokens ADD SessionId UNIQUEIDENTIFIER NULL;
    PRINT 'Column "RefreshTokens.SessionId" added.';
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_RefreshTokens_SessionId' AND object_id = OBJECT_ID('RefreshTokens'))
BEGIN
    CREATE INDEX IX_RefreshTokens_SessionId ON RefreshTokens (SessionId);
    PRINT 'Index "IX_RefreshTokens_SessionId" created.';
END
GO

------------------------------------------------------------
-- ADMINISTRATOR MIGRATION: done by the API at startup, not here
------------------------------------------------------------
-- An install that has accounts but no administrator (it predates in-app admin management)
-- gets one when the API starts: the INITIAL_ADMIN_EMAIL account if that setting is set,
-- otherwise the oldest account with a confirmed email. It lives in the API (see
-- AdminBootstrapOnStartup) because this script can't read app settings, and must not hand
-- admin to someone else before the setting is applied.

------------------------------------------------------------
-- ADMIN ACCOUNT MANAGEMENT (added to existing databases too)
------------------------------------------------------------
-- Marks an account the inactive-account removal (hosted mode) must never delete.
IF COL_LENGTH('Users', 'IsPermanent') IS NULL
BEGIN
    ALTER TABLE Users ADD IsPermanent BIT NOT NULL CONSTRAINT DF_Users_IsPermanent DEFAULT 0;
    PRINT 'Column "Users.IsPermanent" added.';
END
GO

-- Access tokens issued before this moment (UTC) are refused. Set when an administrator
-- sets the user's password, so the user is signed out at once rather than when the
-- 15-minute access token expires. NULL = no token has been invalidated.
IF COL_LENGTH('Users', 'TokensValidAfter') IS NULL
BEGIN
    ALTER TABLE Users ADD TokensValidAfter DATETIME2 NULL;
    PRINT 'Column "Users.TokensValidAfter" added.';
END
GO

------------------------------------------------------------
-- LAST LOGIN ADDRESS (admin page "Last login" location)
------------------------------------------------------------
-- The address of the latest sign-in that started a session. The country is not stored:
-- the API looks it up when the admin page loads.
IF COL_LENGTH('Users', 'LastLoginIp') IS NULL
BEGIN
    ALTER TABLE Users ADD LastLoginIp NVARCHAR(45) NULL;
    PRINT 'Column "Users.LastLoginIp" added.';
END
GO

------------------------------------------------------------
-- ACCOUNT SUSPENSION (added to existing databases too)
------------------------------------------------------------
-- When the account was suspended (UTC). NULL = not suspended. A suspended account can't sign in
-- and its access is cut at once; its files, shares and quota are kept. A suspended administrator
-- doesn't count towards the "at least one administrator" rule.
IF COL_LENGTH('Users', 'SuspendedAt') IS NULL
BEGIN
    ALTER TABLE Users ADD SuspendedAt DATETIME2 NULL;
    PRINT 'Column "Users.SuspendedAt" added.';
END
GO

------------------------------------------------------------
-- HOSTED MODE: inactive-account removal and the first-login notice (added to existing databases too)
------------------------------------------------------------
-- Last sign-in or use of the app (UTC), for the inactivity clock. Written at sign-in and when the
-- access token is renewed (at most once an hour). New accounts start at the time they're created.
-- Existing accounts start from their last login, or when they were created.
IF COL_LENGTH('Users', 'LastActiveAt') IS NULL
BEGIN
    ALTER TABLE Users ADD LastActiveAt DATETIME2 NULL CONSTRAINT DF_Users_LastActiveAt DEFAULT SYSUTCDATETIME();
    PRINT 'Column "Users.LastActiveAt" added.';
    EXEC('UPDATE Users SET LastActiveAt = COALESCE(LastLogin, CreatedAt, SYSUTCDATETIME()) WHERE LastActiveAt IS NULL');
END
GO

-- When the user was warned that their account would be removed for inactivity (UTC). NULL = not
-- warned; cleared as soon as they use the app again.
IF COL_LENGTH('Users', 'InactivityWarnedAt') IS NULL
BEGIN
    ALTER TABLE Users ADD InactivityWarnedAt DATETIME2 NULL;
    PRINT 'Column "Users.InactivityWarnedAt" added.';
END
GO

-- When the user dismissed the hosted-mode notice (UTC). NULL = not yet dismissed.
IF COL_LENGTH('Users', 'HostedNoticeDismissedAt') IS NULL
BEGIN
    ALTER TABLE Users ADD HostedNoticeDismissedAt DATETIME2 NULL;
    PRINT 'Column "Users.HostedNoticeDismissedAt" added.';
END
GO

------------------------------------------------------------
-- ADMINISTRATORS ARE PERMANENT (idempotent; also applied to existing databases)
------------------------------------------------------------
UPDATE Users SET IsPermanent = 1 WHERE IsAdmin = 1 AND IsPermanent = 0;
GO

------------------------------------------------------------
-- MASTER KEY STATE
------------------------------------------------------------
-- One row saying which ENCRYPTION_MASTER_KEY the database is encrypted with: a one-way
-- fingerprint of the key (reveals nothing usable), never the key. The API checks it at start
-- and refuses a different key; the rotate-master-key command updates it in the same
-- transaction that re-wraps every stored secret. RecoveryHashKey is the recovery-code hashing
-- key carried over a rotation (itself protected with the current master key), NULL when the
-- key derived from the master key is in use. The row is created by the first start of the API
-- (or the first rotation).
IF NOT EXISTS (SELECT *
FROM INFORMATION_SCHEMA.TABLES
WHERE TABLE_NAME = 'MasterKeyState')
BEGIN
    CREATE TABLE MasterKeyState
    (
        Id TINYINT NOT NULL,
        KeyFingerprint CHAR(64) NOT NULL,
        RecoveryHashKey NVARCHAR(200) NULL,
        RotatedAt DATETIME2 NULL,
        CreatedAt DATETIME2 NOT NULL CONSTRAINT DF_MasterKeyState_CreatedAt DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_MasterKeyState PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT CK_MasterKeyState_OneRow CHECK (Id = 1)
    );
    PRINT 'Table "MasterKeyState" created.';
END
GO

------------------------------------------------------------
-- ACCOUNTS CREATED BY AN ADMINISTRATOR (added to existing databases too)
------------------------------------------------------------
-- They don't count towards the site-wide sign-up limits (Hosted:MaxSignupsPerHour/Day). Accounts
-- from before this column count as sign-ups.
IF COL_LENGTH('Users', 'CreatedByAdmin') IS NULL
BEGIN
    ALTER TABLE Users ADD CreatedByAdmin BIT NOT NULL CONSTRAINT DF_Users_CreatedByAdmin DEFAULT 0;
    PRINT 'Column "Users.CreatedByAdmin" added.';
END
GO
