-- MCP profile tables and an illustrative profile for the built-in MCP server.
-- Replace the example path before using the profile. No server credentials are seeded.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.McpProject', N'U') IS NULL
CREATE TABLE owl.McpProject (
    McpProjectID             INT                 IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    Path                     NVARCHAR(500)       NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_McpProject_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_McpProject_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_McpProject PRIMARY KEY (McpProjectID),
    CONSTRAINT UQ_McpProject_Name UNIQUE (Name)
);
GO

IF OBJECT_ID(N'owl.McpProfile', N'U') IS NULL
CREATE TABLE owl.McpProfile (
    McpProfileID             INT                 IDENTITY(1,1) NOT NULL,
    McpProjectID             INT                 NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    Description              NVARCHAR(500)       NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_McpProfile_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_McpProfile_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_McpProfile PRIMARY KEY (McpProfileID),
    CONSTRAINT UQ_McpProfile_Name UNIQUE (Name)
);
GO

IF OBJECT_ID(N'owl.McpProfileMcp', N'U') IS NULL
CREATE TABLE owl.McpProfileMcp (
    McpProfileMcpID          INT                 IDENTITY(1,1) NOT NULL,
    McpProfileID             INT                 NOT NULL,
    AgentProviderTypeID      INT                 NOT NULL,
    McpID                    INT                 NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_McpProfileMcp_CreateDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_McpProfileMcp PRIMARY KEY (McpProfileMcpID),
    CONSTRAINT UQ_McpProfileMcp UNIQUE (McpProfileID, AgentProviderTypeID, McpID)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_McpProfile_McpProject')
ALTER TABLE owl.McpProfile ADD CONSTRAINT FK_McpProfile_McpProject FOREIGN KEY (McpProjectID) REFERENCES owl.McpProject(McpProjectID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_McpProfileMcp_McpProfile')
ALTER TABLE owl.McpProfileMcp ADD CONSTRAINT FK_McpProfileMcp_McpProfile FOREIGN KEY (McpProfileID) REFERENCES owl.McpProfile(McpProfileID) ON DELETE CASCADE;
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_McpProfileMcp_AgentProviderType')
ALTER TABLE owl.McpProfileMcp ADD CONSTRAINT FK_McpProfileMcp_AgentProviderType FOREIGN KEY (AgentProviderTypeID) REFERENCES owl.AgentProviderType(AgentProviderTypeID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_McpProfileMcp_Mcp')
ALTER TABLE owl.McpProfileMcp ADD CONSTRAINT FK_McpProfileMcp_Mcp FOREIGN KEY (McpID) REFERENCES owl.Mcp(McpID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_McpProfileMcp_Mcp' AND object_id = OBJECT_ID(N'owl.McpProfileMcp'))
    CREATE INDEX IX_McpProfileMcp_Mcp ON owl.McpProfileMcp (McpID) INCLUDE (AgentProviderTypeID);
GO

CREATE OR ALTER TRIGGER owl.TR_McpProject_ModifiedDate ON owl.McpProject AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.McpProject t INNER JOIN inserted i ON t.McpProjectID = i.McpProjectID; END;
GO

CREATE OR ALTER TRIGGER owl.TR_McpProfile_ModifiedDate ON owl.McpProfile AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.McpProfile t INNER JOIN inserted i ON t.McpProfileID = i.McpProfileID; END;
GO

INSERT INTO owl.McpProject (Name, Path)
SELECT N'example-project', N'C:\work\example-project'
WHERE NOT EXISTS (SELECT 1 FROM owl.McpProject WHERE Name = N'example-project');
GO

INSERT INTO owl.McpProfile (McpProjectID, Name, Description)
SELECT p.McpProjectID, N'example-local', N'Example profile using the OwlAgents MCP server.'
FROM owl.McpProject p
WHERE p.Name = N'example-project'
  AND NOT EXISTS (SELECT 1 FROM owl.McpProfile WHERE Name = N'example-local');
GO

INSERT INTO owl.McpProfileMcp (McpProfileID, AgentProviderTypeID, McpID)
SELECT p.McpProfileID, a.AgentProviderTypeID, m.McpID
FROM owl.McpProfile p
JOIN owl.McpProject j ON j.McpProjectID = p.McpProjectID
CROSS JOIN owl.AgentProviderType a
CROSS JOIN owl.Mcp m
WHERE p.Name = N'example-local'
  AND j.Name = N'example-project'
  AND a.ProviderKey IN (N'claude', N'codex', N'pi', N'grok')
  AND m.Name = N'owl-agents'
  AND NOT EXISTS (SELECT 1 FROM owl.McpProfileMcp x
                  WHERE x.McpProfileID = p.McpProfileID
                    AND x.AgentProviderTypeID = a.AgentProviderTypeID
                    AND x.McpID = m.McpID);
GO
