-- =============================================================================
-- OwlAgents migracion 113 - owl.Prompt pierde AgentProviderID y PromptTypeID (BD OwlAgents)
-- =============================================================================
-- Un prompt pasa a ser solo nombre + texto. Se van sus dos lookups:
--
-- * AgentProviderID ataba el prompt a un proveedor (owl.AgentProviderType). Hoy el proveedor sale
--   SIEMPRE de la fila de owl.Agent (o del preset de owl.AgentSessionConfig), nunca del prompt. La
--   unica logica que lo leia era la validacion "prompt y modelo del mismo proveedor" de the issue tracker, que
--   sobra por lo mismo: un prompt es texto y se puede mandar a cualquier proveedor.
-- * PromptTypeID clasificaba el prompt en Plan/Code. Esa clasificacion la sustituyo el preset de
--   owl.AgentSessionConfig, que ya empareja agente + prompt + estado de ticket. Con la columna se va
--   tambien la tabla lookup owl.PromptType, que no la usaba nadie mas, y su trigger.
--
-- Se pierden datos: el proveedor y el tipo de cada prompt no se pueden reconstruir despues.
-- Los clientes dejan de poder filtrar prompts por tipo; listan todos.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 113_PromptDropProviderAndType.sql
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.FK_Prompt_AgentProviderType', N'F') IS NOT NULL
    ALTER TABLE owl.Prompt DROP CONSTRAINT FK_Prompt_AgentProviderType;
GO

IF OBJECT_ID(N'owl.FK_Prompt_PromptTypeID', N'F') IS NOT NULL
    ALTER TABLE owl.Prompt DROP CONSTRAINT FK_Prompt_PromptTypeID;
GO

-- La vista publica las dos columnas. Sin SCHEMABINDING el DROP COLUMN no falla, pero deja la vista
-- rota (error al leerla) hasta recrearla, asi que se recrea primero y se borran las columnas despues.
CREATE OR ALTER VIEW owl.vw_OwlAgentsCache
AS
SELECT
    SYSUTCDATETIME() AS GeneratedAtUtc,
    JSON_QUERY((
        SELECT p.PromptID, p.Name, p.Value, p.ModifiedDate
        FROM owl.Prompt p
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

IF COL_LENGTH(N'owl.Prompt', N'AgentProviderID') IS NOT NULL
    ALTER TABLE owl.Prompt DROP COLUMN AgentProviderID;
GO

IF COL_LENGTH(N'owl.Prompt', N'PromptTypeID') IS NOT NULL
    ALTER TABLE owl.Prompt DROP COLUMN PromptTypeID;
GO

-- El lookup se queda sin consumidores: fuera su trigger y su tabla.
IF OBJECT_ID(N'owl.TR_PromptType_ModifiedDate', N'TR') IS NOT NULL
    DROP TRIGGER owl.TR_PromptType_ModifiedDate;
GO

IF OBJECT_ID(N'owl.PromptType', N'U') IS NOT NULL
    DROP TABLE owl.PromptType;
GO

IF COL_LENGTH(N'owl.Prompt', N'AgentProviderID') IS NOT NULL
    THROW 50113, 'La migracion 113 no borro owl.Prompt.AgentProviderID.', 1;
GO

IF COL_LENGTH(N'owl.Prompt', N'PromptTypeID') IS NOT NULL
    THROW 50113, 'La migracion 113 no borro owl.Prompt.PromptTypeID.', 1;
GO

IF OBJECT_ID(N'owl.PromptType', N'U') IS NOT NULL
    THROW 50113, 'La migracion 113 no borro owl.PromptType.', 1;
GO
