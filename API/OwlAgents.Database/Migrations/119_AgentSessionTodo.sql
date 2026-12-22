-- Proyeccion de tareas rpiv-todo por sesion. Idempotente: no toca filas si la tabla ya existe.
-- No aplicar con sesiones vivas sin autorizacion explicita.
IF OBJECT_ID(N'owl.AgentSessionTodo', N'U') IS NULL
CREATE TABLE owl.AgentSessionTodo (
    InternalSessionId NVARCHAR(50)  NOT NULL CONSTRAINT PK_AgentSessionTodo PRIMARY KEY,
    Provider          NVARCHAR(50)  NOT NULL,
    Source            NVARCHAR(20)  NOT NULL,
    Version           BIGINT        NOT NULL,
    SourceEventId     NVARCHAR(200) NULL,
    SnapshotJson      NVARCHAR(MAX) NULL,
    Total             INT           NOT NULL,
    Pending           INT           NOT NULL,
    InProgress        INT           NOT NULL,
    Completed         INT           NOT NULL,
    ActiveText        NVARCHAR(200) NULL,
    IsPartial         BIT           NOT NULL CONSTRAINT DF_AgentSessionTodo_IsPartial DEFAULT (0),
    ScannedLastSeq    BIGINT        NULL,
    UpdatedAt         DATETIME2(7)  NOT NULL CONSTRAINT DF_AgentSessionTodo_UpdatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT FK_AgentSessionTodo_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession (InternalSessionId) ON DELETE CASCADE,
    CONSTRAINT CK_AgentSessionTodo_Source CHECK (Source IN (N'live', N'output', N'transcript', N'none'))
);
GO
