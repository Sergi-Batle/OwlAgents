SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
-- 115: index-backed pagination and workspace filtering for owl.AgentSession.
-- Replay-safe for deployed installations. Prompts/Metadata remain out of index.
IF OBJECT_ID(N'owl.AgentSession', N'U') IS NOT NULL
AND NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'owl.AgentSession') AND name = 'IX_AgentSession_OwnerRecent'
)
BEGIN
    CREATE INDEX IX_AgentSession_OwnerRecent
        ON owl.AgentSession (OwnerUserId, CreatedAt DESC, InternalSessionId DESC)
        INCLUDE (Status, MachineId, WorkspaceId);
END;
GO

IF OBJECT_ID(N'owl.AgentSession', N'U') IS NOT NULL
AND NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'owl.AgentSession') AND name = 'IX_AgentSession_OwnerWorkspaceRecent'
)
BEGIN
    CREATE INDEX IX_AgentSession_OwnerWorkspaceRecent
        ON owl.AgentSession (OwnerUserId, WorkspaceId, CreatedAt DESC, InternalSessionId DESC)
        INCLUDE (Status, MachineId);
END;
GO
