SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
-- 117: esperas durables (owl.AgentWait + miembros + eventos) para clientes HTTP con ventanas cortas
-- (ChatGPT, Grok Bot). NO aplicada en este cambio: se aplica a mano cuando se publique la API.
-- Una espera solo OBSERVA turnos: no arranca, no manda ni para sesiones. SQL es la fuente de verdad;
-- el coordinador de la API reanuda las esperas activas tras un reinicio. Re-ejecutable.
IF OBJECT_ID(N'owl.AgentWait', N'U') IS NULL
CREATE TABLE owl.AgentWait (
    WaitId                   NVARCHAR(50)        NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    -- Explicita del cliente o derivada de miembros + anclas: el mismo registro no crea otra espera.
    IdempotencyKey           NVARCHAR(200)       NOT NULL,
    -- SHA-256 del registro normalizado: la misma key con otro contenido es un conflicto.
    RequestHash              NVARCHAR(64)        NOT NULL,
    Mode                     NVARCHAR(10)        NOT NULL,
    PoolId                   NVARCHAR(100)       NULL,
    -- Declarado por el cliente; solo diagnostico, nunca autoriza.
    ClientKind               NVARCHAR(40)        NULL,
    Status                   NVARCHAR(30)        NOT NULL,
    LastEventId              BIGINT              NOT NULL CONSTRAINT DF_AgentWait_LastEventId DEFAULT (0),
    InactivitySeconds        INT                 NOT NULL CONSTRAINT DF_AgentWait_Inactivity DEFAULT (0),
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWait_CreatedAt DEFAULT (sysutcdatetime()),
    UpdatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWait_UpdatedAt DEFAULT (sysutcdatetime()),
    LastEvaluatedAt          DATETIME2(7)        NULL,
    -- Plazo logico de la observacion (no un socket HTTP).
    ExpiresAt                DATETIME2(7)        NOT NULL,
    CompletedAt              DATETIME2(7)        NULL,
    -- Retencion tras terminar: el resultado se puede releer hasta entonces.
    PurgeAfter               DATETIME2(7)        NULL,
    CONSTRAINT PK_AgentWait PRIMARY KEY (WaitId),
    CONSTRAINT CK_AgentWait_Mode CHECK (Mode IN (N'single', N'pool'))
);
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_AgentWait_OwnerIdempotency' AND object_id = OBJECT_ID(N'owl.AgentWait')
)
    CREATE UNIQUE INDEX UX_AgentWait_OwnerIdempotency
        ON owl.AgentWait (OwnerUserId, IdempotencyKey);
GO

-- Lote del coordinador: esperas vivas, las menos recientemente evaluadas primero.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentWait_Open' AND object_id = OBJECT_ID(N'owl.AgentWait')
)
    CREATE INDEX IX_AgentWait_Open
        ON owl.AgentWait (LastEvaluatedAt, WaitId)
        INCLUDE (OwnerUserId, Status, ExpiresAt)
        WHERE CompletedAt IS NULL;
GO

-- Cuota de esperas vivas por propietario.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentWait_OwnerOpen' AND object_id = OBJECT_ID(N'owl.AgentWait')
)
    CREATE INDEX IX_AgentWait_OwnerOpen
        ON owl.AgentWait (OwnerUserId)
        WHERE CompletedAt IS NULL;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentWait_PurgeAfter' AND object_id = OBJECT_ID(N'owl.AgentWait')
)
    CREATE INDEX IX_AgentWait_PurgeAfter
        ON owl.AgentWait (PurgeAfter)
        WHERE PurgeAfter IS NOT NULL;
GO

IF OBJECT_ID(N'owl.AgentWaitMember', N'U') IS NULL
CREATE TABLE owl.AgentWaitMember (
    WaitId                   NVARCHAR(50)        NOT NULL,
    MemberId                 NVARCHAR(100)       NOT NULL,
    Ordinal                  INT                 NOT NULL,
    InternalSessionId        NVARCHAR(50)        NOT NULL,
    -- SourceEventId de la burbuja del turno (AgentTurnRefs). NULL = anclado solo por AfterSeq.
    TurnRef                  NVARCHAR(200)       NULL,
    AnchorSeq                BIGINT              NOT NULL,
    -- Checkpoint del coordinador: se reanuda aqui tras un reinicio.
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
    -- Borrar una sesion no debe quedar bloqueado por una observacion.
    CONSTRAINT FK_AgentWaitMember_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession (InternalSessionId) ON DELETE CASCADE
);
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentWaitMember_Session' AND object_id = OBJECT_ID(N'owl.AgentWaitMember')
)
    CREATE INDEX IX_AgentWaitMember_Session
        ON owl.AgentWaitMember (InternalSessionId);
GO

IF OBJECT_ID(N'owl.AgentWaitEvent', N'U') IS NULL
CREATE TABLE owl.AgentWaitEvent (
    WaitId                   NVARCHAR(50)        NOT NULL,
    -- Secuencia POR ESPERA asignada bajo el bloqueo de la fila owl.AgentWait: un lector con
    -- afterEventId nunca se salta un evento que se confirme despues.
    EventId                  BIGINT              NOT NULL,
    MemberId                 NVARCHAR(100)       NULL,
    InternalSessionId        NVARCHAR(50)        NULL,
    Type                     NVARCHAR(30)        NOT NULL,
    SessionStatus            INT                 NULL,
    SourceSeq                BIGINT              NULL,
    QuestionRequestId        NVARCHAR(64)        NULL,
    Detail                   NVARCHAR(400)       NULL,
    -- (miembro, tipo, transicion): reevaluar no duplica eventos.
    DedupKey                 NVARCHAR(200)       NOT NULL,
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentWaitEvent_CreatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentWaitEvent PRIMARY KEY (WaitId, EventId),
    CONSTRAINT FK_AgentWaitEvent_Wait FOREIGN KEY (WaitId)
        REFERENCES owl.AgentWait (WaitId) ON DELETE CASCADE
);
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_AgentWaitEvent_Dedup' AND object_id = OBJECT_ID(N'owl.AgentWaitEvent')
)
    CREATE UNIQUE INDEX UX_AgentWaitEvent_Dedup
        ON owl.AgentWaitEvent (WaitId, DedupKey);
GO
