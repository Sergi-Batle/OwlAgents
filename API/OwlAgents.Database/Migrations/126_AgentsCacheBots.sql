-- 126: incorpora bots y formas al final de la cache sin cambiar las columnas anteriores.
-- El binario anterior sigue leyendo su lista explicita de diez columnas mientras se redespliega.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.vw_OwlAgentsCache', N'V') IS NULL
    THROW 50126, 'Falta owl.vw_OwlAgentsCache: aplicar antes las migraciones de cache.', 1;
GO

IF OBJECT_ID(N'owl.Bot', N'U') IS NULL OR OBJECT_ID(N'owl.BotShapeType', N'U') IS NULL
   OR COL_LENGTH(N'owl.Bot', N'Name') IS NULL OR COL_LENGTH(N'owl.Bot', N'SkillID') IS NULL
   OR NOT EXISTS (SELECT 1 FROM sys.columns
                  WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'AgentID' AND is_nullable=1)
    THROW 50126, 'Falta el esquema de bots: aplicar antes las migraciones 122-125.', 1;
GO

IF OBJECT_ID(N'owl.Agent', N'U') IS NULL OR OBJECT_ID(N'owl.Skill', N'U') IS NULL
   OR OBJECT_ID(N'owl.TicketStatus', N'U') IS NULL
    THROW 50126, 'Faltan los catalogos usados por la cache de agentes.', 1;
GO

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
    -- Se conservan el limite y el prompt truncado de la migracion 110.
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
    )) AS TicketStatuses,
    COALESCE(JSON_QUERY((
        SELECT b.BotID, b.Name, b.AgentID, a.Name AS AgentName, b.BotShapeTypeID,
               sh.Name AS ShapeName, b.SkillID, sk.Name AS SkillName, b.Color
        FROM owl.Bot b
        JOIN owl.BotShapeType sh ON sh.BotShapeTypeID = b.BotShapeTypeID
        LEFT JOIN owl.Agent a ON a.AgentConfigID = b.AgentID
        LEFT JOIN owl.Skill sk ON sk.SkillID = b.SkillID
        ORDER BY b.Name, b.BotID
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )), N'[]') AS Bots,
    COALESCE(JSON_QUERY((
        SELECT BotShapeTypeID, Name
        FROM owl.BotShapeType
        ORDER BY BotShapeTypeID
        FOR JSON PATH, INCLUDE_NULL_VALUES
    )), N'[]') AS BotShapeTypes;
GO

-- Validacion final: mismos nombres y posiciones para lectores anteriores, mas dos JSON validos.
IF EXISTS (
    SELECT 1
    FROM (VALUES (1, N'GeneratedAtUtc'), (2, N'Prompts'), (3, N'AgentProviders'),
                 (4, N'LlmTypes'), (5, N'Machines'), (6, N'Sessions'), (7, N'AgentConfigs'),
                 (8, N'Skills'), (9, N'SessionConfigs'), (10, N'TicketStatuses'),
                 (11, N'Bots'), (12, N'BotShapeTypes')) expected(Ordinal, Name)
    LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(N'owl.vw_OwlAgentsCache')
                          AND c.column_id=expected.Ordinal AND c.name=expected.Name
    WHERE c.column_id IS NULL
)
    THROW 50126, 'La migracion 126 no dejo las columnas compatibles de la cache.', 1;
GO

IF NOT EXISTS (SELECT 1 FROM owl.vw_OwlAgentsCache WHERE ISJSON(Bots)=1 AND ISJSON(BotShapeTypes)=1)
    THROW 50126, 'La migracion 126 no dejo JSON valido de bots y formas.', 1;
GO
