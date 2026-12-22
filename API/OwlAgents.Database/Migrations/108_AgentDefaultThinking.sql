-- =============================================================================
-- OwlAgents migracion 108 - thinking por defecto de cada configuracion de owl.Agent
-- =============================================================================
-- El arranque de sesion deja de aceptar provider/model sueltos: sale siempre de una fila de
-- owl.Agent. El nivel de thinking pasa a ser parte de esa configuracion. NULL = sin configurar,
-- que el cliente resuelve como 'high'. Sin DEFAULT en la columna: el fallback vive en un solo
-- sitio y NULL sigue significando heredar.
--
-- La vista de cache alimenta la misma entidad AgentConfigData que /configs/search, asi que se
-- reemite aqui con el LEFT JOIN y las columnas nuevas: si no, la ruta de cache devuelve configs
-- sin ProviderKey donde la de busqueda lo devuelve lleno.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 108_AgentDefaultThinking.sql
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.Agent', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'owl.Agent') AND name = N'DefaultThinking')
BEGIN
    ALTER TABLE owl.Agent ADD DefaultThinking NVARCHAR(20) NULL;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID(N'owl.Agent') AND name = N'DefaultThinking')
    THROW 50108, 'La migracion 108 no pudo anadir owl.Agent.DefaultThinking.', 1;
GO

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
    JSON_QUERY((
        SELECT InternalSessionId, MachineId, OwnerUserId, IdempotencyKey, ExternalSessionId, Provider,
               Repo, Worktree, Prompt, Status, StatusReason, LastSeq, CreatedAt, StartedAt, EndedAt,
               LlmTypeID, PromptID, Thinking, ExternalRefType, ExternalRefId, Metadata, Title, WorkspaceId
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
    )) AS AgentConfigs;
GO
