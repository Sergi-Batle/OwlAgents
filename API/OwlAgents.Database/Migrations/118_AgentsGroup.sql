SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
-- 118: grupos de agentes y jerarquia entre sesiones.
-- NO aplicada en este cambio: se aplica a mano ANTES de publicar la API que la usa. Re-ejecutable.
--
-- owl.AgentsGroup es un contenedor reutilizable del propietario (OwnerUserId): agrupa sesiones que
-- cooperan (coordinador externo + agentes, o padre + hijos). owl.AgentSession gana cuatro columnas
-- NULL, asi que las sesiones legacy siguen igual: sin grupo, sin padre, sin rol.
--   AgentsGroupID            grupo de la sesion (FK owl.AgentsGroup).
--   ParentInternalSessionId  sesion padre (FK a la propia tabla). Un hijo hereda el grupo del padre.
--   AgentRole                rol libre ("planner", "reviewer"...). Solo descriptivo.
--   AgentCapabilities        lista normalizada separada por comas ("code,review,sql"). Solo descriptiva.
-- MessagePolicy decide quien puede mandar mensajes identificados dentro del grupo:
--   group  cualquier miembro a cualquier miembro (por defecto);
--   tree   solo padre <-> hijo y hermanos (mismo padre);
--   none   ningun mensaje entre agentes (el propietario sigue pudiendo mandar a todos).
-- La API detecta si esta migracion falta y degrada: las sesiones se leen igual y las operaciones de
-- grupo responden GROUPS_UNAVAILABLE.
IF OBJECT_ID(N'owl.AgentsGroup', N'U') IS NULL
CREATE TABLE owl.AgentsGroup (
    AgentsGroupID            INT IDENTITY(1,1)   NOT NULL,
    OwnerUserId              NVARCHAR(100)       NOT NULL,
    Name                     NVARCHAR(200)       NOT NULL,
    Description              NVARCHAR(1000)      NULL,
    MessagePolicy            NVARCHAR(20)        NOT NULL CONSTRAINT DF_AgentsGroup_MessagePolicy DEFAULT (N'group'),
    -- Etiquetas libres del propietario (JSON objeto string->string), p. ej. {"coordinator":"chatgpt"}.
    Metadata                 NVARCHAR(MAX)       NULL,
    CreatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentsGroup_CreatedAt DEFAULT (sysutcdatetime()),
    UpdatedAt                DATETIME2(7)        NOT NULL CONSTRAINT DF_AgentsGroup_UpdatedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_AgentsGroup PRIMARY KEY (AgentsGroupID),
    CONSTRAINT CK_AgentsGroup_MessagePolicy CHECK (MessagePolicy IN (N'group', N'tree', N'none'))
);
GO

-- El nombre identifica el grupo dentro del propietario: crear dos veces el mismo nombre lo reutiliza.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_AgentsGroup_OwnerName' AND object_id = OBJECT_ID(N'owl.AgentsGroup')
)
    CREATE UNIQUE INDEX UX_AgentsGroup_OwnerName ON owl.AgentsGroup (OwnerUserId, Name);
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentsGroup_OwnerRecent' AND object_id = OBJECT_ID(N'owl.AgentsGroup')
)
    CREATE INDEX IX_AgentsGroup_OwnerRecent ON owl.AgentsGroup (OwnerUserId, UpdatedAt DESC, AgentsGroupID DESC);
GO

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

IF OBJECT_ID(N'owl.FK_AgentSession_AgentsGroup', N'F') IS NULL
    ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_AgentsGroup
        FOREIGN KEY (AgentsGroupID) REFERENCES owl.AgentsGroup (AgentsGroupID);
GO

-- Sin cascada: un padre con hijos no se borra por accidente (la API no borra sesiones).
IF OBJECT_ID(N'owl.FK_AgentSession_Parent', N'F') IS NULL
    ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_Parent
        FOREIGN KEY (ParentInternalSessionId) REFERENCES owl.AgentSession (InternalSessionId);
GO

-- Roster del grupo y arbol: ambos filtrados, las sesiones legacy no ocupan el indice.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentSession_Group' AND object_id = OBJECT_ID(N'owl.AgentSession')
)
    CREATE INDEX IX_AgentSession_Group
        ON owl.AgentSession (AgentsGroupID, CreatedAt, InternalSessionId)
        INCLUDE (OwnerUserId, ParentInternalSessionId, Status)
        WHERE AgentsGroupID IS NOT NULL;
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_AgentSession_Parent' AND object_id = OBJECT_ID(N'owl.AgentSession')
)
    CREATE INDEX IX_AgentSession_Parent
        ON owl.AgentSession (ParentInternalSessionId)
        INCLUDE (OwnerUserId, AgentsGroupID)
        WHERE ParentInternalSessionId IS NOT NULL;
GO

IF OBJECT_ID(N'owl.AgentsGroup', N'U') IS NULL
   OR COL_LENGTH(N'owl.AgentSession', N'AgentsGroupID') IS NULL
   OR COL_LENGTH(N'owl.AgentSession', N'ParentInternalSessionId') IS NULL
   OR COL_LENGTH(N'owl.AgentSession', N'AgentRole') IS NULL
   OR COL_LENGTH(N'owl.AgentSession', N'AgentCapabilities') IS NULL
    THROW 50118, 'La migracion 118 no dejo owl.AgentsGroup y las columnas de grupo de owl.AgentSession.', 1;
GO
