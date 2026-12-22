-- =============================================================================
-- OwlAgents migracion 110 - recorte del bloque Sessions de la cache de arranque
-- =============================================================================
-- Medido contra la API viva: GET /api/v1/agents/cache devolvia 902 KB, de los que
-- 853 KB eran el array Sessions (203 filas con el Prompt entero). El arranque del
-- escritorio paga esa descarga antes de pintar nada.
--
-- Dos recortes, ambos compatibles con los clientes actuales:
--   * TOP (50): el rail pagina de 10 en 10, asi que 50 son cinco paginas. El
--     listado completo sigue disponible en POST /api/v1/agents/sessions/search,
--     que es lo que usan el refresco de sesiones y el agrupado por ticket.
--   * LEFT(Prompt, 240): OwlDesktop, the desktop client, OwlMobile y OwlMobileDev
--     pintan el titulo de la fila con la PRIMERA LINEA del Prompt cuando la
--     sesion no trae Title. Con 240 caracteres esa linea cabe entera. Quitar la
--     columna romperia esos titulos, por eso se trunca en vez de eliminarse.
--
-- Metadata se conserva: the desktop client y OwlMobileDev leen metadata.ticketId del
-- LISTADO para agrupar sesiones por ticket.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 110_AgentsCacheSessionsTrim.sql
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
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
    )) AS Skills;
GO
