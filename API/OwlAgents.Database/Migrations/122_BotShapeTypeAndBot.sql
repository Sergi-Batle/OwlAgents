-- 122: Bot shape lookup + per-agent avatar configuration (WinUI 3 native engine, fase 0).
-- Source: https://github.com/ArvinYin1/grokbot-animation-anatomy
-- Idempotente. Sin datos owl.Bot iniciales (requieren un Agent existente).
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.Agent', N'U') IS NULL
    THROW 50122, 'Falta owl.Agent: aplicar primero el esquema de OwlAgents.', 1;
GO

/* Fase 0 de avatares nativos WinUI 3: catalogo de formas del GrokBot anatomy. */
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

/* Configuracion del avatar asociada a owl.Agent.AgentConfigID. */
IF OBJECT_ID(N'owl.Bot', N'U') IS NULL
CREATE TABLE owl.Bot (
    BotID                    INT             IDENTITY(1,1) NOT NULL,
    AgentID                  INT             NOT NULL,
    BotShapeTypeID           INT             NOT NULL,
    SystemPromptPath         NVARCHAR(MAX)   NULL,
    Color                    NVARCHAR(100)   NULL,
    CONSTRAINT PK_Bot PRIMARY KEY (BotID)
);
GO

IF OBJECT_ID(N'owl.FK_Bot_Agent', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_Agent
        FOREIGN KEY (AgentID) REFERENCES owl.Agent(AgentConfigID);
GO

IF OBJECT_ID(N'owl.FK_Bot_BotShapeType', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_BotShapeType
        FOREIGN KEY (BotShapeTypeID) REFERENCES owl.BotShapeType(BotShapeTypeID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_AgentID')
    CREATE INDEX IX_Bot_AgentID ON owl.Bot(AgentID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_BotShapeTypeID')
    CREATE INDEX IX_Bot_BotShapeTypeID ON owl.Bot(BotShapeTypeID);
GO

-- Los 25 nombres son los de shapes.names en js/vendor/grok-recipes.json.
-- Los alias publicos NO son nuevas formas: blob/sphereWide -> sphere,
-- spark -> sparkle, star -> star6, heart -> heartChubby, hexagon -> hex.
-- El alias "arch" apunta a "horseshoe" en el JSON, no incluido en shapes.names;
-- se conserva la forma canonica "arch" sin inventar la forma "horseshoe".
INSERT INTO owl.BotShapeType (Name)
SELECT src.Name
FROM (VALUES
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

IF OBJECT_ID(N'owl.Bot', N'U') IS NULL OR OBJECT_ID(N'owl.BotShapeType', N'U') IS NULL
    THROW 50122, 'La migracion 122 no creo las tablas Bot y BotShapeType.', 1;
GO
