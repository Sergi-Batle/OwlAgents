-- Register the built-in OwlAgents MCP name (idempotent).

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.Mcp', N'U') IS NULL
CREATE TABLE owl.Mcp (
    McpID                    INT                 IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_Mcp_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_Mcp_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_Mcp PRIMARY KEY (McpID),
    CONSTRAINT UQ_Mcp_Name UNIQUE (Name)
);
GO

CREATE OR ALTER TRIGGER owl.TR_Mcp_ModifiedDate ON owl.Mcp AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.Mcp t INNER JOIN inserted i ON t.McpID = i.McpID; END;
GO

INSERT INTO owl.Mcp (Name)
SELECT N'owl-agents'
WHERE NOT EXISTS (SELECT 1 FROM owl.Mcp WHERE Name = N'owl-agents');
GO
