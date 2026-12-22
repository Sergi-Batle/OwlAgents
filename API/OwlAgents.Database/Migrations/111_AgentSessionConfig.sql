-- =============================================================================
-- OwlAgents migracion 111 - owl.AgentSessionConfig (BD OwlAgents)
-- =============================================================================
-- Presets de arranque de sesion: "con que agente, con que prompt y para que estado de ticket".
-- La pestaña Sesiones de la seccion Agents crea y edita estas filas; el arranque las lee para
-- rellenar el formulario sin que el usuario repita la combinacion cada vez.
--
-- PromptID y TicketStatusID son opcionales: un preset puede ser solo "agente X", o "agente X con
-- prompt P", o ademas atarse a una fase del ticket.
--
-- TicketStatusID NO lleva FK a proposito. owl.TicketStatus es tabla de the issue tracker y OwlAgents no
-- depende de tablas de the issue tracker desde la migracion 036 (la que retiro FK_AgentSession_Ticket). El id
-- se valida en Business contra el catalogo, igual que ExternalRefId.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 111_AgentSessionConfig.sql
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.AgentSessionConfig', N'U') IS NULL
CREATE TABLE owl.AgentSessionConfig (
    AgentSessionConfigID     INT                 IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    AgentID                  INT                 NOT NULL,
    PromptID                 INT                 NULL,
    TicketStatusID           INT                 NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSessionConfig_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSessionConfig_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentSessionConfig PRIMARY KEY (AgentSessionConfigID),
    -- Borrar el agente se lleva sus presets: sin agente el preset no puede arrancar nada.
    CONSTRAINT FK_AgentSessionConfig_Agent FOREIGN KEY (AgentID)
        REFERENCES owl.Agent(AgentConfigID) ON DELETE CASCADE,
    -- Borrar el prompt deja el preset sin prompt en vez de bloquear el borrado: la columna ya es
    -- opcional y DELETE /prompts tiene que seguir funcionando.
    CONSTRAINT FK_AgentSessionConfig_Prompt FOREIGN KEY (PromptID)
        REFERENCES owl.Prompt(PromptID) ON DELETE SET NULL
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSessionConfig_Agent' AND object_id = OBJECT_ID(N'owl.AgentSessionConfig'))
    CREATE INDEX IX_AgentSessionConfig_Agent ON owl.AgentSessionConfig (AgentID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSessionConfig_TicketStatus' AND object_id = OBJECT_ID(N'owl.AgentSessionConfig'))
    CREATE INDEX IX_AgentSessionConfig_TicketStatus ON owl.AgentSessionConfig (TicketStatusID)
        WHERE ([TicketStatusID] IS NOT NULL);
GO

CREATE OR ALTER TRIGGER owl.TR_AgentSessionConfig_ModifiedDate ON owl.AgentSessionConfig AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.AgentSessionConfig t INNER JOIN inserted i ON t.AgentSessionConfigID = i.AgentSessionConfigID; END;
GO

-- La cache de arranque de agentes suma los presets y el catalogo de estados de ticket. owl.TicketStatus
-- es de the issue tracker y se lee en solo lectura, exactamente igual que ya se hace con owl.Skill.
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
               sc.CreateDate, sc.ModifiedDate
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

IF OBJECT_ID(N'owl.AgentSessionConfig', N'U') IS NULL
    THROW 50111, 'La migracion 111 no creo owl.AgentSessionConfig.', 1;
GO
