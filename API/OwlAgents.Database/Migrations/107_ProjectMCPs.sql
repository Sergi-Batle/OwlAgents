-- =============================================================================
-- OwlAgents migracion 107 - MCP asignados directamente a Projects de OwlDesktop
-- =============================================================================
-- ProjectDetail mantiene owl.AgentWorkspace; ProjectID referencia su WorkspaceId.
-- El modelo de perfiles de la 106 se retira completo: no tiene consumidores de runtime y
-- ProjectDetail necesita una relacion directa proyecto/MCP.
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.McpProfileMcp', N'U') IS NOT NULL
    DROP TABLE owl.McpProfileMcp;
GO

IF OBJECT_ID(N'owl.McpProfile', N'U') IS NOT NULL
    DROP TABLE owl.McpProfile;
GO

IF OBJECT_ID(N'owl.McpProject', N'U') IS NOT NULL
    DROP TABLE owl.McpProject;
GO

IF OBJECT_ID(N'owl.ProjectMCPs', N'U') IS NULL
CREATE TABLE owl.ProjectMCPs (
    ProjectMCPID             INT                 IDENTITY(1,1) NOT NULL,
    ProjectID                NVARCHAR(50)        NOT NULL,
    McpID                    INT                 NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_ProjectMCPs_CreateDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_ProjectMCPs PRIMARY KEY (ProjectMCPID),
    CONSTRAINT UQ_ProjectMCPs UNIQUE (ProjectID, McpID),
    CONSTRAINT FK_ProjectMCPs_Project FOREIGN KEY (ProjectID) REFERENCES owl.AgentWorkspace(WorkspaceId),
    CONSTRAINT FK_ProjectMCPs_Mcp FOREIGN KEY (McpID) REFERENCES owl.Mcp(McpID)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ProjectMCPs_Mcp' AND object_id = OBJECT_ID(N'owl.ProjectMCPs'))
    CREATE INDEX IX_ProjectMCPs_Mcp ON owl.ProjectMCPs (McpID);
GO

IF OBJECT_ID(N'owl.ProjectMCPs', N'U') IS NULL
    THROW 50107, 'La migracion 107 no creo owl.ProjectMCPs.', 1;
GO

IF OBJECT_ID(N'owl.McpProject', N'U') IS NOT NULL
   OR OBJECT_ID(N'owl.McpProfile', N'U') IS NOT NULL
   OR OBJECT_ID(N'owl.McpProfileMcp', N'U') IS NOT NULL
    THROW 50107, 'La migracion 107 no retiro el modelo MCP de perfiles.', 1;
GO
