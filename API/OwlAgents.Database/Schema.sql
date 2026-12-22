-- Standalone SQL Server schema and lookup data for OwlAgents.
-- Apply to an empty OwlAgents database with a SQL Server client that supports GO.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID(N'owl') IS NULL
    EXEC (N'CREATE SCHEMA owl AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'owl.TicketStatus', N'U') IS NULL
CREATE TABLE owl.TicketStatus (
    TicketStatusID INT IDENTITY(1,1) NOT NULL,
    Value          NVARCHAR(100)     NOT NULL,
    CreateDate     DATETIME2(7)      NOT NULL CONSTRAINT DF_OwlTicketStatus_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate   DATETIME2(7)      NOT NULL CONSTRAINT DF_OwlTicketStatus_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_OwlTicketStatus PRIMARY KEY (TicketStatusID),
    CONSTRAINT UQ_OwlTicketStatus_Value UNIQUE (Value)
);
GO

INSERT INTO owl.TicketStatus (Value)
SELECT v.Value FROM (VALUES (N'Plan'),
              (N'Code'),
              (N'Test'),
              (N'Approve'),
              (N'Complete')) AS v(Value)
WHERE NOT EXISTS (SELECT 1 FROM owl.TicketStatus x WHERE x.Value = v.Value);
GO

IF OBJECT_ID(N'owl.Skill', N'U') IS NULL
CREATE TABLE owl.Skill (
    SkillID      INT IDENTITY(1,1) NOT NULL,
    Name         NVARCHAR(200)     NOT NULL,
    Description  NVARCHAR(MAX)     NULL,
    [Value]      NVARCHAR(MAX)     NULL,
    CreateDate   DATETIME2(7)      NOT NULL CONSTRAINT DF_OwlSkill_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate DATETIME2(7)      NOT NULL CONSTRAINT DF_OwlSkill_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_OwlSkill PRIMARY KEY (SkillID),
    CONSTRAINT UQ_OwlSkill_Name UNIQUE (Name)
);
GO

CREATE OR ALTER TRIGGER owl.TR_Skill_ModifiedDate ON owl.Skill AFTER UPDATE AS
BEGIN SET NOCOUNT ON;
    UPDATE t SET ModifiedDate = SYSUTCDATETIME()
    FROM owl.Skill t INNER JOIN inserted i ON t.SkillID = i.SkillID;
END;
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

IF OBJECT_ID(N'owl.AgentProviderType', N'U') IS NULL
CREATE TABLE owl.AgentProviderType (
    AgentProviderTypeID      INT                 IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(50)        NOT NULL,
    ProviderKey            NVARCHAR(50)        NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentProviderType_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentProviderType_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentProviderType PRIMARY KEY (AgentProviderTypeID),
    CONSTRAINT UQ_AgentProviderType_Name UNIQUE (Name)
);
GO

IF OBJECT_ID(N'owl.LlmType', N'U') IS NULL
CREATE TABLE owl.LlmType (
    LlmTypeID                INT                 IDENTITY(1,1) NOT NULL,
    AgentProviderTypeID      INT                 NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_LlmType_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_LlmType_ModifiedDate DEFAULT (sysutcdatetime()),
    ModelId               NVARCHAR(100)       NULL,
    ThinkingOptions          NVARCHAR(200)       NULL,
    CONSTRAINT PK_LlmType PRIMARY KEY (LlmTypeID),
    CONSTRAINT UQ_LlmType_Provider_Name UNIQUE (AgentProviderTypeID, Name)
);
GO

IF OBJECT_ID(N'owl.Agent', N'U') IS NULL
CREATE TABLE owl.Agent (
    AgentConfigID            INT                 IDENTITY(1,1) NOT NULL,
    LlmTypeID                INT                 NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    Description              NVARCHAR(MAX)       NULL,
    DefaultThinking          NVARCHAR(20)        NULL,
    CONSTRAINT PK_Agent PRIMARY KEY (AgentConfigID)
);
GO

IF OBJECT_ID(N'owl.BotShapeType', N'U') IS NULL
CREATE TABLE owl.BotShapeType (
    BotShapeTypeID           INT             IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(100)   NOT NULL,
    CreateDate               DATETIME2(7)    NOT NULL CONSTRAINT DF_BotShapeType_CreateDate DEFAULT (SYSUTCDATETIME()),
    ModifiedDate             DATETIME2(7)    NOT NULL CONSTRAINT DF_BotShapeType_ModifiedDate DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_BotShapeType PRIMARY KEY (BotShapeTypeID),
    CONSTRAINT UQ_BotShapeType_Name UNIQUE (Name)
);
GO

IF OBJECT_ID(N'owl.Bot', N'U') IS NULL
CREATE TABLE owl.Bot (
    BotID                    INT             IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(100)   NULL,
    AgentID                  INT             NULL,
    BotShapeTypeID           INT             NOT NULL,
    SkillID                  INT             NULL,
    Color                    NVARCHAR(100)   NULL,
    CONSTRAINT PK_Bot PRIMARY KEY (BotID)
);
GO

IF OBJECT_ID(N'owl.AgentPrompt', N'U') IS NULL
CREATE TABLE owl.AgentPrompt (
    AgentPromptID            INT                 IDENTITY(1,1) NOT NULL,
    AgentID                  INT                 NOT NULL,
    PromptID                 INT                 NOT NULL,
    CONSTRAINT PK_AgentPrompt PRIMARY KEY (AgentPromptID),
    CONSTRAINT UQ_AgentPrompt_Agent_Prompt UNIQUE (AgentID, PromptID)
);
GO

IF OBJECT_ID(N'owl.Prompt', N'U') IS NULL
CREATE TABLE owl.Prompt (
    PromptID                 INT                 IDENTITY(1,1) NOT NULL,
    Value                    NVARCHAR(MAX)       NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_Prompt_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_Prompt_ModifiedDate DEFAULT (sysutcdatetime()),
    Name                     NVARCHAR(100)       NULL,
    CONSTRAINT PK_Prompt PRIMARY KEY (PromptID)
);
GO

IF OBJECT_ID(N'owl.AgentSessionConfig', N'U') IS NULL
CREATE TABLE owl.AgentSessionConfig (
    AgentSessionConfigID     INT                 IDENTITY(1,1) NOT NULL,
    Name                     NVARCHAR(100)       NOT NULL,
    AgentID                  INT                 NOT NULL,
    PromptID                 INT                 NULL,
    TicketStatusID           INT                 NULL,
    IsDevSession             BIT                 NOT NULL CONSTRAINT DF_AgentSessionConfig_IsDevSession DEFAULT (0),
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSessionConfig_CreateDate DEFAULT (sysutcdatetime()),
    ModifiedDate             DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSessionConfig_ModifiedDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentSessionConfig PRIMARY KEY (AgentSessionConfigID)
);
GO

IF OBJECT_ID(N'owl.AgentMachine', N'U') IS NULL
CREATE TABLE owl.AgentMachine (
    MachineId                NVARCHAR(100)       NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    DisplayName              NVARCHAR(200)       NULL,
    TokenHash                NVARCHAR(128)       NOT NULL,
    IsOnline                 BIT                 NOT NULL CONSTRAINT DF_AgentMachine_IsOnline DEFAULT ((0)),
    RuntimeAvailable                 BIT                 NOT NULL CONSTRAINT DF_AgentMachine_RuntimeAvailable DEFAULT ((0)),
    LastSeenAt               DATETIME2(7)        NULL,
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentMachine_CreatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentMachine PRIMARY KEY (MachineId)
);
GO

/* Grupos de agentes del propietario (mig. 118): contenedor reutilizable de sesiones que cooperan.
   MessagePolicy: group (cualquier miembro), tree (padre/hijo/hermanos) o none. */
IF OBJECT_ID(N'owl.AgentsGroup', N'U') IS NULL
CREATE TABLE owl.AgentsGroup (
    AgentsGroupID            INT IDENTITY(1,1)   NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    Name                     NVARCHAR(200)       NOT NULL,
    Description              NVARCHAR(1000)      NULL,
    MessagePolicy            NVARCHAR(20)        NOT NULL CONSTRAINT DF_AgentsGroup_MessagePolicy DEFAULT (N'group'),
    Metadata                 NVARCHAR(MAX)       NULL,
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentsGroup_CreatedAt DEFAULT (sysutcdatetime()),
    UpdatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentsGroup_UpdatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentsGroup PRIMARY KEY (AgentsGroupID),
    CONSTRAINT CK_AgentsGroup_MessagePolicy CHECK (MessagePolicy IN (N'group', N'tree', N'none'))
);
GO

IF OBJECT_ID(N'owl.AgentSession', N'U') IS NULL
CREATE TABLE owl.AgentSession (
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    MachineId                NVARCHAR(100)       NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    IdempotencyKey           NVARCHAR(100)       NOT NULL,
    ExternalSessionId             NVARCHAR(100)       NULL,
    Provider                 NVARCHAR(50)        NOT NULL,
    Repo                     NVARCHAR(500)       NOT NULL,
    Worktree                 NVARCHAR(300)       NULL,
    Prompt                   NVARCHAR(MAX)       NOT NULL,
    Status                   INT                 NOT NULL CONSTRAINT DF_AgentSession_Status DEFAULT ((1)),
    StatusReason             NVARCHAR(500)       NULL,
    LastSeq                  BIGINT              NOT NULL CONSTRAINT DF_AgentSession_LastSeq DEFAULT ((0)),
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSession_CreatedAt DEFAULT (sysutcdatetime()),
    StartedAt                DATETIME2(7)        NULL,
    EndedAt                  DATETIME2(7)        NULL,
    LlmTypeID                INT                 NULL,
    PromptID                 INT                 NULL,
    Thinking                 NVARCHAR(20)        NULL,
    /* Vinculo generico con el dominio que pidio la sesion (mig. 025): una sesion nacida de un ticket de
       the issue tracker llega con ExternalRefType='ticket' y ExternalRefId=<ExternalIssue>. En BD existentes queda
       ademas la columna TicketID (legacy, sin FK desde la mig. 036); este schema ya no la crea. */
    ExternalRefType          NVARCHAR(40)        NULL,
    ExternalRefId            NVARCHAR(200)       NULL,
    Metadata                 NVARCHAR(MAX)       NULL,
    Title                    NVARCHAR(200)       NULL,
    /* Workspace del catalogo en el que corre la sesion (mig. 026). NULL = ruta libre (legacy). */
    WorkspaceId              NVARCHAR(50)        NULL,
    /* Cooperacion entre sesiones (mig. 118). NULL = sesion suelta (legacy). Un hijo hereda el grupo
       del padre; rol y capacidades son descriptivos. */
    AgentsGroupID            INT                 NULL,
    ParentInternalSessionId  NVARCHAR(50)        NULL,
    AgentRole                NVARCHAR(100)       NULL,
    AgentCapabilities        NVARCHAR(1000)      NULL,
    CONSTRAINT PK_AgentSession PRIMARY KEY (InternalSessionId)
);
GO

/* BD creadas antes de la mig. 118: el CREATE de arriba no corre y las columnas llegan por aqui. */
IF COL_LENGTH(N'owl.AgentSession', N'AgentsGroupID') IS NULL
    ALTER TABLE owl.AgentSession ADD AgentsGroupID INT NULL;
GO
IF COL_LENGTH(N'owl.AgentSession', N'ParentInternalSessionId') IS NULL
    ALTER TABLE owl.AgentSession ADD ParentInternalSessionId NVARCHAR(50) NULL;
GO
IF COL_LENGTH(N'owl.AgentSession', N'AgentRole') IS NULL
    ALTER TABLE owl.AgentSession ADD AgentRole NVARCHAR(100) NULL;
GO
IF COL_LENGTH(N'owl.AgentSession', N'AgentCapabilities') IS NULL
    ALTER TABLE owl.AgentSession ADD AgentCapabilities NVARCHAR(1000) NULL;
GO

/* Proyeccion de tareas rpiv-todo (mig. 119). Una fila por sesion; el listado no lee SnapshotJson. */
IF OBJECT_ID(N'owl.AgentSessionTodo', N'U') IS NULL
CREATE TABLE owl.AgentSessionTodo (
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    Provider                 NVARCHAR(50)        NOT NULL,
    Source                   NVARCHAR(20)        NOT NULL,
    Version                  BIGINT              NOT NULL,
    SourceEventId            NVARCHAR(200)       NULL,
    SnapshotJson             NVARCHAR(MAX)       NULL,
    Total                    INT                 NOT NULL,
    Pending                  INT                 NOT NULL,
    InProgress               INT                 NOT NULL,
    Completed                INT                 NOT NULL,
    ActiveText               NVARCHAR(200)       NULL,
    IsPartial                BIT                 NOT NULL CONSTRAINT DF_AgentSessionTodo_IsPartial DEFAULT (0),
    ScannedLastSeq           BIGINT              NULL,
    UpdatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSessionTodo_UpdatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentSessionTodo PRIMARY KEY (InternalSessionId),
    CONSTRAINT FK_AgentSessionTodo_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession (InternalSessionId) ON DELETE CASCADE,
    CONSTRAINT CK_AgentSessionTodo_Source CHECK (Source IN (N'live', N'output', N'transcript', N'none'))
);
GO

/* Consumidores de la API de agentes (mig. 027). Se guarda solo el hash del token. */
IF OBJECT_ID(N'owl.AgentApiClient', N'U') IS NULL
CREATE TABLE owl.AgentApiClient (
    ClientId                 NVARCHAR(50)        NOT NULL,
    Name                     NVARCHAR(200)       NOT NULL,
    TokenHash                NVARCHAR(200)       NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    Scopes                   NVARCHAR(300)       NULL,
    RateLimitPerMinute       INT                 NOT NULL CONSTRAINT DF_AgentApiClient_RateLimit DEFAULT ((0)),
    IsEnabled                BIT                 NOT NULL CONSTRAINT DF_AgentApiClient_IsEnabled DEFAULT ((1)),
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentApiClient_CreatedAt DEFAULT (sysutcdatetime()),
    LastSeenAt               DATETIME2(7)        NULL,
    CONSTRAINT PK_AgentApiClient PRIMARY KEY (ClientId)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentApiClient_TokenHash' AND object_id = OBJECT_ID(N'owl.AgentApiClient'))
    CREATE UNIQUE INDEX UX_AgentApiClient_TokenHash ON owl.AgentApiClient (TokenHash);
GO

/* Webhooks salientes de sesiones de agente (mig. 028). Secreto en claro: material sensible. */
IF OBJECT_ID(N'owl.AgentWebhook', N'U') IS NULL
CREATE TABLE owl.AgentWebhook (
    WebhookId                NVARCHAR(50)        NOT NULL,
    OwnerUserId              NVARCHAR(100)       NULL,
    Url                      NVARCHAR(500)       NOT NULL,
    Secret                   NVARCHAR(200)       NOT NULL,
    Events                   NVARCHAR(300)       NULL,
    IsEnabled                BIT                 NOT NULL CONSTRAINT DF_AgentWebhook_IsEnabled DEFAULT ((1)),
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWebhook_CreatedAt DEFAULT (sysutcdatetime()),
    LastAttemptAt            DATETIME2(7)        NULL,
    LastStatus               INT                 NULL,
    LastError                NVARCHAR(500)       NULL,
    CONSTRAINT PK_AgentWebhook PRIMARY KEY (WebhookId)
);
GO

/* Catalogo de raices donde se permite arrancar agentes (mig. 026). */
IF OBJECT_ID(N'owl.AgentWorkspace', N'U') IS NULL
CREATE TABLE owl.AgentWorkspace (
    WorkspaceId              NVARCHAR(50)        NOT NULL,
    Name                     NVARCHAR(200)       NOT NULL,
    RootPath                 NVARCHAR(500)       NOT NULL,
    AllowedProviders         NVARCHAR(300)       NULL,
    MaxConcurrentSessions    INT                 NOT NULL CONSTRAINT DF_AgentWorkspace_MaxConcurrent DEFAULT ((0)),
    IsEnabled                BIT                 NOT NULL CONSTRAINT DF_AgentWorkspace_IsEnabled DEFAULT ((1)),
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWorkspace_CreatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentWorkspace PRIMARY KEY (WorkspaceId)
);
GO

IF OBJECT_ID(N'owl.ProjectMCPs', N'U') IS NULL
CREATE TABLE owl.ProjectMCPs (
    ProjectMCPID             INT                 IDENTITY(1,1) NOT NULL,
    ProjectID                NVARCHAR(50)        NOT NULL,
    McpID                    INT                 NOT NULL,
    CreateDate               DATETIME2(7)        NOT NULL CONSTRAINT DF_ProjectMCPs_CreateDate DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_ProjectMCPs PRIMARY KEY (ProjectMCPID),
    CONSTRAINT UQ_ProjectMCPs UNIQUE (ProjectID, McpID)
);
GO

IF OBJECT_ID(N'owl.AgentSessionOutput', N'U') IS NULL
CREATE TABLE owl.AgentSessionOutput (
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    Seq                      BIGINT              NOT NULL,
    Stream                   NVARCHAR(20)        NOT NULL CONSTRAINT DF_AgentSessionOutput_Stream DEFAULT ('agent'),
    Chunk                    NVARCHAR(MAX)       NOT NULL,
    Ts                       DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentSessionOutput_Ts DEFAULT (sysutcdatetime()),
    SourceEventId            NVARCHAR(200)       NOT NULL,
    MessageId                NVARCHAR(200)       NULL,
    Phase                    NVARCHAR(12)        NOT NULL CONSTRAINT DF_AgentSessionOutput_Phase DEFAULT (N'final'),
    Title                    NVARCHAR(MAX)       NULL,
    Detail                   NVARCHAR(MAX)       NULL,
    CONSTRAINT PK_AgentSessionOutput PRIMARY KEY (InternalSessionId, Seq)
);
GO

IF OBJECT_ID(N'owl.AgentSessionOutputDedup', N'U') IS NULL
CREATE TABLE owl.AgentSessionOutputDedup (
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    SourceEventId            NVARCHAR(200)       NOT NULL,
    Seq                      BIGINT              NOT NULL,
    CONSTRAINT PK_AgentSessionOutputDedup PRIMARY KEY (InternalSessionId, SourceEventId)
);
GO

IF OBJECT_ID(N'owl.AgentSessionUsage', N'U') IS NULL
CREATE TABLE owl.AgentSessionUsage (
    UsageId BIGINT IDENTITY(1,1) NOT NULL,
    InternalSessionId NVARCHAR(50) NOT NULL,
    ProviderTurnId NVARCHAR(200) NULL, Kind NVARCHAR(20) NOT NULL,
    InputTokens BIGINT NULL, OutputTokens BIGINT NULL, CacheReadTokens BIGINT NULL, CacheWriteTokens BIGINT NULL,
    ContextUsedTokens BIGINT NULL, ContextWindowTokens BIGINT NULL, ContextPercent DECIMAL(9,4) NULL,
    CostUsd DECIMAL(18,8) NULL, Purpose NVARCHAR(100) NULL,
    CounterKind NVARCHAR(20) NOT NULL CONSTRAINT DF_AgentSessionUsage_CounterKind DEFAULT N'delta',
    Source NVARCHAR(100) NULL, ObservedAt DATETIME2(7) NULL, EventId NVARCHAR(128) NULL,
    TotalTokens BIGINT NULL, ContextKind NVARCHAR(50) NULL,
    CostCounterKind NVARCHAR(20) NULL,
    RecordedAt DATETIME2(7) NOT NULL CONSTRAINT DF_AgentSessionUsage_RecordedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentSessionUsage PRIMARY KEY (UsageId)
);
GO

IF OBJECT_ID(N'owl.AgentProviderLimits',N'U') IS NULL
CREATE TABLE owl.AgentProviderLimits (
    InternalSessionId nvarchar(50) NOT NULL CONSTRAINT PK_AgentProviderLimits PRIMARY KEY,
    PayloadJson nvarchar(max) NOT NULL,
    ObservedAt datetime2(7) NOT NULL,
    CONSTRAINT FK_AgentProviderLimits_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE,
    CONSTRAINT CK_AgentProviderLimits_Json CHECK (ISJSON(PayloadJson)=1)
);
GO

IF OBJECT_ID(N'owl.AgentSessionAttachment', N'U') IS NULL
CREATE TABLE owl.AgentSessionAttachment (
    AttachmentId NVARCHAR(50) NOT NULL, InternalSessionId NVARCHAR(50) NOT NULL,
    Name NVARCHAR(260) NOT NULL, MimeType NVARCHAR(100) NOT NULL, Content VARBINARY(MAX) NOT NULL,
    Length BIGINT NOT NULL, CreatedAt DATETIME2(7) NOT NULL CONSTRAINT DF_AgentSessionAttachment_CreatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentSessionAttachment PRIMARY KEY (AttachmentId),
    CONSTRAINT FK_AgentSessionAttachment_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE
);
GO

IF OBJECT_ID(N'owl.AgentSessionInputQueue', N'U') IS NULL
CREATE TABLE owl.AgentSessionInputQueue (
    QueueId BIGINT IDENTITY(1,1) NOT NULL, InternalSessionId NVARCHAR(50) NOT NULL,
    IdempotencyKey NVARCHAR(100) NOT NULL, Kind NVARCHAR(20) NOT NULL, InputJson NVARCHAR(MAX) NOT NULL,
    Status NVARCHAR(20) NOT NULL CONSTRAINT DF_AgentSessionInputQueue_Status DEFAULT (N'pending'),
    CreatedAt DATETIME2(7) NOT NULL CONSTRAINT DF_AgentSessionInputQueue_CreatedAt DEFAULT (sysutcdatetime()), DispatchedAt DATETIME2(7) NULL,
    CONSTRAINT PK_AgentSessionInputQueue PRIMARY KEY (QueueId),
    CONSTRAINT UX_AgentSessionInputQueue_Idem UNIQUE(InternalSessionId, IdempotencyKey),
    CONSTRAINT FK_AgentSessionInputQueue_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE
);
GO

IF OBJECT_ID(N'owl.AgentSessionCompaction', N'U') IS NULL
CREATE TABLE owl.AgentSessionCompaction (
    OperationId NVARCHAR(50) NOT NULL, InternalSessionId NVARCHAR(50) NOT NULL, IdempotencyKey NVARCHAR(100) NOT NULL,
    Status NVARCHAR(20) NOT NULL, Reason NVARCHAR(500) NULL,
    CreatedAt DATETIME2(7) NOT NULL CONSTRAINT DF_AgentSessionCompaction_CreatedAt DEFAULT (sysutcdatetime()), CompletedAt DATETIME2(7) NULL,
    CONSTRAINT PK_AgentSessionCompaction PRIMARY KEY (OperationId),
    CONSTRAINT UX_AgentSessionCompaction_Idem UNIQUE(InternalSessionId, IdempotencyKey),
    CONSTRAINT FK_AgentSessionCompaction_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'UX_AgentSessionCompaction_Active' AND object_id=OBJECT_ID(N'owl.AgentSessionCompaction'))
    CREATE UNIQUE INDEX UX_AgentSessionCompaction_Active
        ON owl.AgentSessionCompaction(InternalSessionId) WHERE Status=N'started';
GO

/* ---- FKs ---- */
IF OBJECT_ID(N'owl.FK_LlmType_AgentProviderType', N'F') IS NULL
ALTER TABLE owl.LlmType ADD CONSTRAINT FK_LlmType_AgentProviderType FOREIGN KEY (AgentProviderTypeID) REFERENCES owl.AgentProviderType(AgentProviderTypeID);
GO

IF OBJECT_ID(N'owl.FK_Agent_LlmType', N'F') IS NULL
ALTER TABLE owl.Agent ADD CONSTRAINT FK_Agent_LlmType FOREIGN KEY (LlmTypeID) REFERENCES owl.LlmType(LlmTypeID);
GO

IF OBJECT_ID(N'owl.FK_Bot_Agent', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_Agent
        FOREIGN KEY (AgentID) REFERENCES owl.Agent(AgentConfigID) ON DELETE SET NULL;
GO

IF OBJECT_ID(N'owl.FK_Bot_BotShapeType', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_BotShapeType
        FOREIGN KEY (BotShapeTypeID) REFERENCES owl.BotShapeType(BotShapeTypeID);
GO

IF OBJECT_ID(N'owl.FK_Bot_Skill', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_Skill
        FOREIGN KEY (SkillID) REFERENCES owl.Skill(SkillID) ON DELETE SET NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_AgentID')
    CREATE INDEX IX_Bot_AgentID ON owl.Bot(AgentID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_BotShapeTypeID')
    CREATE INDEX IX_Bot_BotShapeTypeID ON owl.Bot(BotShapeTypeID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_SkillID')
    CREATE INDEX IX_Bot_SkillID ON owl.Bot(SkillID);
GO

IF OBJECT_ID(N'owl.FK_AgentPrompt_Agent', N'F') IS NULL
ALTER TABLE owl.AgentPrompt ADD CONSTRAINT FK_AgentPrompt_Agent FOREIGN KEY (AgentID) REFERENCES owl.Agent(AgentConfigID) ON DELETE CASCADE;
GO

IF OBJECT_ID(N'owl.FK_AgentPrompt_Prompt', N'F') IS NULL
ALTER TABLE owl.AgentPrompt ADD CONSTRAINT FK_AgentPrompt_Prompt FOREIGN KEY (PromptID) REFERENCES owl.Prompt(PromptID) ON DELETE CASCADE;
GO

/* TicketStatusID de owl.AgentSessionConfig no lleva FK: owl.TicketStatus es de the issue tracker y este lado no
   depende de sus tablas desde la mig. 036. Lo valida Business contra el catalogo. */
IF OBJECT_ID(N'owl.FK_AgentSessionConfig_Agent', N'F') IS NULL
ALTER TABLE owl.AgentSessionConfig ADD CONSTRAINT FK_AgentSessionConfig_Agent FOREIGN KEY (AgentID) REFERENCES owl.Agent(AgentConfigID) ON DELETE CASCADE;
GO

IF OBJECT_ID(N'owl.FK_AgentSessionConfig_Prompt', N'F') IS NULL
ALTER TABLE owl.AgentSessionConfig ADD CONSTRAINT FK_AgentSessionConfig_Prompt FOREIGN KEY (PromptID) REFERENCES owl.Prompt(PromptID) ON DELETE SET NULL;
GO

IF OBJECT_ID(N'owl.FK_AgentSession_LlmType', N'F') IS NULL
ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_LlmType FOREIGN KEY (LlmTypeID) REFERENCES owl.LlmType(LlmTypeID);
GO

IF OBJECT_ID(N'owl.FK_AgentSession_Machine', N'F') IS NULL
ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_Machine FOREIGN KEY (MachineId) REFERENCES owl.AgentMachine(MachineId);
GO

IF OBJECT_ID(N'owl.FK_AgentSession_Prompt', N'F') IS NULL
ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_Prompt FOREIGN KEY (PromptID) REFERENCES owl.Prompt(PromptID) ON DELETE SET NULL;
GO

IF OBJECT_ID(N'owl.FK_AgentSession_Workspace', N'F') IS NULL
ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_Workspace FOREIGN KEY (WorkspaceId) REFERENCES owl.AgentWorkspace(WorkspaceId);
GO

IF OBJECT_ID(N'owl.FK_AgentSession_AgentsGroup', N'F') IS NULL
ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_AgentsGroup FOREIGN KEY (AgentsGroupID) REFERENCES owl.AgentsGroup(AgentsGroupID);
GO

/* Sin cascada: un padre con hijos no se borra por accidente. */
IF OBJECT_ID(N'owl.FK_AgentSession_Parent', N'F') IS NULL
ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_Parent FOREIGN KEY (ParentInternalSessionId) REFERENCES owl.AgentSession(InternalSessionId);
GO

IF OBJECT_ID(N'owl.FK_AgentSessionOutput_Session', N'F') IS NULL
ALTER TABLE owl.AgentSessionOutput ADD CONSTRAINT FK_AgentSessionOutput_Session FOREIGN KEY (InternalSessionId) REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE;
GO

IF OBJECT_ID(N'owl.FK_AgentSessionOutputDedup_Session', N'F') IS NULL
ALTER TABLE owl.AgentSessionOutputDedup ADD CONSTRAINT FK_AgentSessionOutputDedup_Session FOREIGN KEY (InternalSessionId) REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE;
GO

IF OBJECT_ID(N'owl.FK_ProjectMCPs_Project', N'F') IS NULL
ALTER TABLE owl.ProjectMCPs ADD CONSTRAINT FK_ProjectMCPs_Project FOREIGN KEY (ProjectID) REFERENCES owl.AgentWorkspace(WorkspaceId);
GO

IF OBJECT_ID(N'owl.FK_ProjectMCPs_Mcp', N'F') IS NULL
ALTER TABLE owl.ProjectMCPs ADD CONSTRAINT FK_ProjectMCPs_Mcp FOREIGN KEY (McpID) REFERENCES owl.Mcp(McpID);
GO

/* ---- Indices ---- */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_MachineExternal' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_MachineExternal ON owl.AgentSession (MachineId, ExternalSessionId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_OwnerStatus' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_OwnerStatus ON owl.AgentSession (OwnerUserId, Status);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_OwnerRecent' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_OwnerRecent
        ON owl.AgentSession (OwnerUserId, CreatedAt DESC, InternalSessionId DESC)
        INCLUDE (Status, MachineId, WorkspaceId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_OwnerWorkspaceRecent' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_OwnerWorkspaceRecent
        ON owl.AgentSession (OwnerUserId, WorkspaceId, CreatedAt DESC, InternalSessionId DESC)
        INCLUDE (Status, MachineId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_ExternalRef' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_ExternalRef ON owl.AgentSession (ExternalRefType, ExternalRefId)
        WHERE ([ExternalRefType] IS NOT NULL);
GO

/* Grupos y arbol de sesiones (mig. 118). Filtrados: las sesiones legacy no ocupan los indices. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentsGroup_OwnerName' AND object_id = OBJECT_ID(N'owl.AgentsGroup'))
    CREATE UNIQUE INDEX UX_AgentsGroup_OwnerName ON owl.AgentsGroup (OwnerUserId, Name);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentsGroup_OwnerRecent' AND object_id = OBJECT_ID(N'owl.AgentsGroup'))
    CREATE INDEX IX_AgentsGroup_OwnerRecent ON owl.AgentsGroup (OwnerUserId, UpdatedAt DESC, AgentsGroupID DESC);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_Group' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_Group
        ON owl.AgentSession (AgentsGroupID, CreatedAt, InternalSessionId)
        INCLUDE (OwnerUserId, ParentInternalSessionId, Status)
        WHERE AgentsGroupID IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSession_Parent' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE INDEX IX_AgentSession_Parent
        ON owl.AgentSession (ParentInternalSessionId)
        INCLUDE (OwnerUserId, AgentsGroupID)
        WHERE ParentInternalSessionId IS NOT NULL;
GO

/* Idempotencia por propietario (mig. 027): global permitia leer la sesion de otro consumidor. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentSession_OwnerIdempotencyKey' AND object_id = OBJECT_ID(N'owl.AgentSession'))
    CREATE UNIQUE INDEX UX_AgentSession_OwnerIdempotencyKey ON owl.AgentSession (OwnerUserId, IdempotencyKey);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentSessionOutput_SourceEvent' AND object_id = OBJECT_ID(N'owl.AgentSessionOutput'))
    CREATE UNIQUE INDEX UX_AgentSessionOutput_SourceEvent ON owl.AgentSessionOutput (InternalSessionId, SourceEventId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ProjectMCPs_Mcp' AND object_id = OBJECT_ID(N'owl.ProjectMCPs'))
    CREATE INDEX IX_ProjectMCPs_Mcp ON owl.ProjectMCPs (McpID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSessionOutput_Message' AND object_id = OBJECT_ID(N'owl.AgentSessionOutput'))
    CREATE INDEX IX_AgentSessionOutput_Message ON owl.AgentSessionOutput (InternalSessionId, MessageId, Seq) INCLUDE (Phase);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSessionConfig_Agent' AND object_id = OBJECT_ID(N'owl.AgentSessionConfig'))
    CREATE INDEX IX_AgentSessionConfig_Agent ON owl.AgentSessionConfig (AgentID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentSessionConfig_TicketStatus' AND object_id = OBJECT_ID(N'owl.AgentSessionConfig'))
    CREATE INDEX IX_AgentSessionConfig_TicketStatus ON owl.AgentSessionConfig (TicketStatusID)
        WHERE ([TicketStatusID] IS NOT NULL);
GO

/* Preguntas nativas pendientes (mig. 116). AnswerJson no guarda secretos. */
IF OBJECT_ID(N'owl.AgentQuestion', N'U') IS NULL
CREATE TABLE owl.AgentQuestion (
    QuestionRequestId        NVARCHAR(64)        NOT NULL,
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    Provider                 NVARCHAR(50)        NOT NULL,
    CorrelationId            NVARCHAR(200)       NOT NULL,
    Method                   NVARCHAR(80)        NULL,
    ThreadId                 NVARCHAR(200)       NULL,
    TurnId                   NVARCHAR(200)       NULL,
    ItemId                   NVARCHAR(200)       NULL,
    ToolUseId                NVARCHAR(200)       NULL,
    State                    NVARCHAR(20)        NOT NULL,
    Replayable               BIT                 NOT NULL CONSTRAINT DF_AgentQuestion_Replayable DEFAULT (1),
    HasSecret                BIT                 NOT NULL CONSTRAINT DF_AgentQuestion_HasSecret DEFAULT (0),
    SchemaJson               NVARCHAR(MAX)       NOT NULL,
    AnswerJson               NVARCHAR(MAX)       NULL,
    AnswerHash               NVARCHAR(64)        NULL,
    IdempotencyKey           NVARCHAR(100)       NULL,
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentQuestion_CreatedAt DEFAULT (sysutcdatetime()),
    ResolvedAt               DATETIME2(7)        NULL,
    Resolution               NVARCHAR(40)        NULL,
    TimeoutMs                INT                 NULL,
    CONSTRAINT PK_AgentQuestion PRIMARY KEY (QuestionRequestId),
    CONSTRAINT FK_AgentQuestion_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession (InternalSessionId)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentQuestion_Correlation' AND object_id = OBJECT_ID(N'owl.AgentQuestion'))
    CREATE UNIQUE INDEX UX_AgentQuestion_Correlation
        ON owl.AgentQuestion (InternalSessionId, Provider, CorrelationId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentQuestion_SessionState' AND object_id = OBJECT_ID(N'owl.AgentQuestion'))
    CREATE INDEX IX_AgentQuestion_SessionState
        ON owl.AgentQuestion (InternalSessionId, State, CreatedAt);
GO

/* Esperas durables (mig. 117): observaciones persistidas de turnos para clientes HTTP con ventanas
   cortas. Solo observan: no arrancan, no mandan ni paran sesiones. */
IF OBJECT_ID(N'owl.AgentWait', N'U') IS NULL
CREATE TABLE owl.AgentWait (
    WaitId                   NVARCHAR(50)        NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    IdempotencyKey           NVARCHAR(200)       NOT NULL,
    RequestHash              NVARCHAR(64)        NOT NULL,
    Mode                     NVARCHAR(10)        NOT NULL,
    PoolId                   NVARCHAR(100)       NULL,
    ClientKind               NVARCHAR(40)        NULL,
    Status                   NVARCHAR(30)        NOT NULL,
    LastEventId              BIGINT              NOT NULL CONSTRAINT DF_AgentWait_LastEventId DEFAULT (0),
    InactivitySeconds        INT                 NOT NULL CONSTRAINT DF_AgentWait_Inactivity DEFAULT (0),
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWait_CreatedAt DEFAULT (sysutcdatetime()),
    UpdatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWait_UpdatedAt DEFAULT (sysutcdatetime()),
    LastEvaluatedAt          DATETIME2(7)        NULL,
    ExpiresAt                DATETIME2(7)        NOT NULL,
    CompletedAt              DATETIME2(7)        NULL,
    PurgeAfter               DATETIME2(7)        NULL,
    CONSTRAINT PK_AgentWait PRIMARY KEY (WaitId),
    CONSTRAINT CK_AgentWait_Mode CHECK (Mode IN (N'single', N'pool'))
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentWait_OwnerIdempotency' AND object_id = OBJECT_ID(N'owl.AgentWait'))
    CREATE UNIQUE INDEX UX_AgentWait_OwnerIdempotency ON owl.AgentWait (OwnerUserId, IdempotencyKey);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentWait_Open' AND object_id = OBJECT_ID(N'owl.AgentWait'))
    CREATE INDEX IX_AgentWait_Open ON owl.AgentWait (LastEvaluatedAt, WaitId)
        INCLUDE (OwnerUserId, Status, ExpiresAt) WHERE CompletedAt IS NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentWait_OwnerOpen' AND object_id = OBJECT_ID(N'owl.AgentWait'))
    CREATE INDEX IX_AgentWait_OwnerOpen ON owl.AgentWait (OwnerUserId) WHERE CompletedAt IS NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentWait_PurgeAfter' AND object_id = OBJECT_ID(N'owl.AgentWait'))
    CREATE INDEX IX_AgentWait_PurgeAfter ON owl.AgentWait (PurgeAfter) WHERE PurgeAfter IS NOT NULL;
GO

IF OBJECT_ID(N'owl.AgentWaitMember', N'U') IS NULL
CREATE TABLE owl.AgentWaitMember (
    WaitId                   NVARCHAR(50)        NOT NULL,
    MemberId                 NVARCHAR(100)       NOT NULL,
    Ordinal                  INT                 NOT NULL,
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    TurnRef                  NVARCHAR(200)       NULL,
    AnchorSeq                BIGINT              NOT NULL,
    LastObservedSeq          BIGINT              NOT NULL,
    LastProgressSeq          BIGINT              NULL,
    ProgressSeen             BIT                 NOT NULL CONSTRAINT DF_AgentWaitMember_Progress DEFAULT (0),
    State                    NVARCHAR(30)        NOT NULL,
    LastStatus               INT                 NULL,
    WaitingQuestionIds       NVARCHAR(1000)      NULL,
    Inactive                 BIT                 NOT NULL CONSTRAINT DF_AgentWaitMember_Inactive DEFAULT (0),
    LastProgressAt           DATETIME2(7)        NOT NULL,
    LastProgressEventAt      DATETIME2(7)        NULL,
    ResolvedAt               DATETIME2(7)        NULL,
    UpdatedAt                DATETIME2(7)        NOT NULL,
    CONSTRAINT PK_AgentWaitMember PRIMARY KEY (WaitId, MemberId),
    CONSTRAINT FK_AgentWaitMember_Wait FOREIGN KEY (WaitId)
        REFERENCES owl.AgentWait (WaitId) ON DELETE CASCADE,
    CONSTRAINT FK_AgentWaitMember_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession (InternalSessionId) ON DELETE CASCADE
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AgentWaitMember_Session' AND object_id = OBJECT_ID(N'owl.AgentWaitMember'))
    CREATE INDEX IX_AgentWaitMember_Session ON owl.AgentWaitMember (InternalSessionId);
GO

IF OBJECT_ID(N'owl.AgentWaitEvent', N'U') IS NULL
CREATE TABLE owl.AgentWaitEvent (
    WaitId                   NVARCHAR(50)        NOT NULL,
    EventId                  BIGINT              NOT NULL,
    MemberId                 NVARCHAR(100)       NULL,
    InternalSessionId        NVARCHAR(50)        NULL,
    Type                     NVARCHAR(30)        NOT NULL,
    SessionStatus            INT                 NULL,
    SourceSeq                BIGINT              NULL,
    QuestionRequestId        NVARCHAR(64)        NULL,
    Detail                   NVARCHAR(400)       NULL,
    DedupKey                 NVARCHAR(200)       NOT NULL,
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWaitEvent_CreatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentWaitEvent PRIMARY KEY (WaitId, EventId),
    CONSTRAINT FK_AgentWaitEvent_Wait FOREIGN KEY (WaitId)
        REFERENCES owl.AgentWait (WaitId) ON DELETE CASCADE
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentWaitEvent_Dedup' AND object_id = OBJECT_ID(N'owl.AgentWaitEvent'))
    CREATE UNIQUE INDEX UX_AgentWaitEvent_Dedup ON owl.AgentWaitEvent (WaitId, DedupKey);
GO

/* ---- Triggers ---- */
CREATE OR ALTER TRIGGER owl.TR_AgentProviderType_ModifiedDate ON owl.AgentProviderType AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.AgentProviderType t INNER JOIN inserted i ON t.AgentProviderTypeID = i.AgentProviderTypeID; END;
GO

CREATE OR ALTER TRIGGER owl.TR_LlmType_ModifiedDate ON owl.LlmType AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.LlmType t INNER JOIN inserted i ON t.LlmTypeID = i.LlmTypeID; END;
GO

CREATE OR ALTER TRIGGER owl.TR_Prompt_ModifiedDate ON owl.Prompt AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.Prompt t INNER JOIN inserted i ON t.PromptID = i.PromptID; END;
GO

CREATE OR ALTER TRIGGER owl.TR_AgentSessionConfig_ModifiedDate ON owl.AgentSessionConfig AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.AgentSessionConfig t INNER JOIN inserted i ON t.AgentSessionConfigID = i.AgentSessionConfigID; END;
GO

CREATE OR ALTER TRIGGER owl.TR_Mcp_ModifiedDate ON owl.Mcp AFTER UPDATE AS
BEGIN SET NOCOUNT ON; UPDATE t SET ModifiedDate = SYSUTCDATETIME() FROM owl.Mcp t INNER JOIN inserted i ON t.McpID = i.McpID; END;
GO

INSERT INTO owl.Mcp (Name)
SELECT N'owl-agents'
WHERE NOT EXISTS (SELECT 1 FROM owl.Mcp WHERE Name = N'owl-agents');
GO

-- Catalogo GrokBot (25 formas canonicas); aliases del JSON no son tipos adicionales.
INSERT INTO owl.BotShapeType (Name)
SELECT src.Name FROM (VALUES
    (N'sphere'),
    (N'cloud'),
    (N'square'),
    (N'sparkle'),
    (N'clover'),
    (N'heartChubby'),
    (N'starFlower'),
    (N'teardrop'),
    (N'tablet'),
    (N'wedge'),
    (N'house'),
    (N'star6'),
    (N'pebble'),
    (N'bean'),
    (N'egg'),
    (N'squircle'),
    (N'capsule'),
    (N'cylinder'),
    (N'hex'),
    (N'gem'),
    (N'crystal'),
    (N'shield'),
    (N'dome'),
    (N'arch'),
    (N'leaf')
) AS src(Name)
WHERE NOT EXISTS (SELECT 1 FROM owl.BotShapeType t WHERE t.Name = src.Name);
GO

INSERT INTO owl.AgentProviderType (Name, ProviderKey)
SELECT v.Name, v.ProviderKey FROM (VALUES (N'claude', N'claude'),
              (N'codex', N'codex'),
              (N'pi', N'pi'),
              (N'grok', N'grok')) AS v(Name, ProviderKey)
WHERE NOT EXISTS (SELECT 1 FROM owl.AgentProviderType x WHERE x.Name = v.Name);
GO

INSERT INTO owl.LlmType (AgentProviderTypeID, Name, ModelId, ThinkingOptions)
SELECT v.AgentProviderTypeID, v.Name, v.ModelId, v.ThinkingOptions FROM (VALUES (1, N'Opus-4.8', N'claude-opus-4-8', N'low,medium,high,xhigh,max'),
              (2, N'GPT-5.5', N'gpt-5.5', N'low,medium,high,xhigh'),
              (3, N'Codex / GPT-5.3-Codex-Spark', N'openai-codex/gpt-5.3-codex-spark', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'Codex / GPT-5.4', N'openai-codex/gpt-5.4', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'Codex / GPT-5.4-Mini', N'openai-codex/gpt-5.4-mini', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'Codex / GPT-5.5', N'openai-codex/gpt-5.5', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'Codex / GPT-5.6-Luna', N'openai-codex/gpt-5.6-luna', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'Codex / GPT-5.6-Sol', N'openai-codex/gpt-5.6-sol', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'Codex / GPT-5.6-Terra', N'openai-codex/gpt-5.6-terra', N'off,minimal,low,medium,high,xhigh,max'),
              (3, N'GitHub / Sonnet-4.6', N'github-copilot/claude-sonnet-4.6', N'off,minimal,low,medium,high,xhigh,max'),
              (2, N'GPT-5.6-Sol', N'gpt-5.6-sol', N'low,medium,high,xhigh,max,ultra'),
              (2, N'GPT-5.6-Terra', N'gpt-5.6-terra', N'low,medium,high,xhigh,max,ultra'),
              (2, N'GPT-5.6-Luna', N'gpt-5.6-luna', N'low,medium,high,xhigh,max'),
              (4, N'Grok 4.5', N'grok-4.5', N'low,medium,high')) AS v(AgentProviderTypeID, Name, ModelId, ThinkingOptions)
WHERE NOT EXISTS (SELECT 1 FROM owl.LlmType x
                  WHERE x.Name = v.Name
                     OR (x.AgentProviderTypeID = v.AgentProviderTypeID AND x.ModelId = v.ModelId));
GO

/* ---- Vista de arranque de la seccion de agentes (mig. 036) ---- */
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
