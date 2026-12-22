SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
-- 116: preguntas interactivas nativas pendientes por sesion.
-- NO aplicada en este cambio. El callback nativo vive en el proceso de la API: si el CLI muere,
-- la fila no se puede reinyectar. AnswerJson no guarda respuestas secretas.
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

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_AgentQuestion_Correlation' AND object_id = OBJECT_ID(N'owl.AgentQuestion')
)
    CREATE UNIQUE INDEX UX_AgentQuestion_Correlation
        ON owl.AgentQuestion (InternalSessionId, Provider, CorrelationId);
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentQuestion_SessionState' AND object_id = OBJECT_ID(N'owl.AgentQuestion')
)
    CREATE INDEX IX_AgentQuestion_SessionState
        ON owl.AgentQuestion (InternalSessionId, State, CreatedAt);
GO
