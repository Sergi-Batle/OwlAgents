-- =============================================================================
-- OwlAgents migracion 112 - owl.AgentSessionConfig.IsDevSession (BD OwlAgents)
-- =============================================================================
-- Marca el preset como "de desarrollo": las sesiones que arranquen con el se usan en la parte
-- the issue tracker (tickets, ramas, evidencias). OwlAgents no sabe nada de eso y no cambia de comportamiento:
-- la columna es solo una etiqueta que el cliente the desktop client escribe y filtra.
--
-- BIT NOT NULL DEFAULT 0: los presets ya existentes quedan como no-dev, que es lo que eran.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 112_AgentSessionConfigIsDevSession.sql
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH(N'owl.AgentSessionConfig', N'IsDevSession') IS NULL
    ALTER TABLE owl.AgentSessionConfig ADD IsDevSession BIT NOT NULL
        CONSTRAINT DF_AgentSessionConfig_IsDevSession DEFAULT (0);
GO

-- La cache de arranque lleva los presets enteros, asi que la vista tiene que publicar la columna
-- nueva o el cliente la leeria siempre en false.
CREATE OR ALTER VIEW owl.vw_OwlAgentsCache
AS
SELECT
    SYSUTCDATETIME() AS GeneratedAtUtc,
    JSON_QUERY((
        SELECT p.PromptID, pt.Name AS PromptTypeName, p.Name, p.Value, p.ModifiedDate, p.AgentProviderID
        FROM owl.Prompt p
        LEFT JOIN owl.PromptType pt ON pt.PromptTypeID = p.PromptTypeID
        ORDER BY p.ModifiedDate DESC, p.PromptID DESC
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS Prompts,
    JSON_QUERY((
        SELECT AgentProviderTypeID, Name, ProviderKey
        FROM owl.AgentProviderType
        ORDER BY AgentProviderTypeID
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS AgentProviders,
    JSON_QUERY((
        SELECT l.LlmTypeID, l.AgentProviderTypeID, l.Name, a.ProviderKey, l.ModelId, l.ThinkingOptions
        FROM owl.LlmType l
        JOIN owl.AgentProviderType a ON a.AgentProviderTypeID = l.AgentProviderTypeID
        ORDER BY l.AgentProviderTypeID, l.LlmTypeID
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS LlmTypes,
    JSON_QUERY((
        SELECT MachineId, OwnerUserId, DisplayName, IsOnline, RuntimeAvailable, LastSeenAt, CreatedAt
        FROM owl.AgentMachine
        ORDER BY DisplayName, MachineId
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS Machines,
    -- Solo las 50 ultimas y con el Prompt truncado (mig. 110): el rail pagina de 10 y usa la
    -- primera linea del Prompt como titulo. El listado completo vive en /sessions/search.
    JSON_QUERY((
        SELECT TOP (50)
               InternalSessionId, MachineId, OwnerUserId, IdempotencyKey, ExternalSessionId, Provider,
               Repo, Worktree, LEFT(Prompt, 240) AS Prompt, Status, StatusReason, LastSeq, CreatedAt,
               StartedAt, EndedAt, LlmTypeID, PromptID, Thinking, ExternalRefType, ExternalRefId,
               Metadata, Title, WorkspaceId
        FROM owl.AgentSession
        ORDER BY CreatedAt DESC
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS Sessions,
    JSON_QUERY((
        SELECT a.AgentConfigID, a.LlmTypeID, l.Name AS LlmTypeName, a.Name, a.Description,
               a.DefaultThinking, p.ProviderKey, l.ModelId, l.ThinkingOptions
        FROM owl.Agent a
        LEFT JOIN owl.LlmType l ON l.LlmTypeID = a.LlmTypeID
        LEFT JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
        ORDER BY a.Name
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS AgentConfigs,
    JSON_QUERY((
        SELECT SkillID, Name, Description
        FROM owl.Skill
        ORDER BY Name
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS Skills,
    JSON_QUERY((
        SELECT sc.AgentSessionConfigID, sc.Name, sc.AgentID, a.Name AS AgentName, sc.PromptID,
               p.Name AS PromptName, sc.TicketStatusID, ts.Value AS TicketStatusName,
               sc.IsDevSession, sc.CreateDate, sc.ModifiedDate
        FROM owl.AgentSessionConfig sc
        LEFT JOIN owl.Agent a ON a.AgentConfigID = sc.AgentID
        LEFT JOIN owl.Prompt p ON p.PromptID = sc.PromptID
        LEFT JOIN owl.TicketStatus ts ON ts.TicketStatusID = sc.TicketStatusID
        ORDER BY sc.Name, sc.AgentSessionConfigID
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS SessionConfigs,
    JSON_QUERY((
        SELECT TicketStatusID, Value
        FROM owl.TicketStatus
        ORDER BY Value
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )) AS TicketStatuses;
GO

IF COL_LENGTH(N'owl.AgentSessionConfig', N'IsDevSession') IS NULL
    THROW 50112, 'La migracion 112 no creo owl.AgentSessionConfig.IsDevSession.', 1;
GO
