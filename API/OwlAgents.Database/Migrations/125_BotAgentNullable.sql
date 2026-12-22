-- 125: owl.Bot.AgentID pasa a ser opcional. Un agente (config de proveedor) puede servir a varios
-- bots; si el agente se borra, sus bots se conservan sin agente en vez de bloquear el borrado.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.Bot', N'U') IS NULL
    THROW 50125, 'Falta owl.Bot: aplicar antes la migracion 122.', 1;
GO

-- La FK y el indice dependen de la columna: se retiran para cambiar la nulabilidad.
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'AgentID' AND is_nullable=0)
BEGIN
    IF OBJECT_ID(N'owl.FK_Bot_Agent', N'F') IS NOT NULL
        ALTER TABLE owl.Bot DROP CONSTRAINT FK_Bot_Agent;
    IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_AgentID')
        DROP INDEX IX_Bot_AgentID ON owl.Bot;
    ALTER TABLE owl.Bot ALTER COLUMN AgentID INT NULL;
END;
GO

IF EXISTS (SELECT 1 FROM sys.foreign_keys
           WHERE object_id=OBJECT_ID(N'owl.FK_Bot_Agent') AND delete_referential_action_desc <> N'SET_NULL')
    ALTER TABLE owl.Bot DROP CONSTRAINT FK_Bot_Agent;
GO

IF OBJECT_ID(N'owl.FK_Bot_Agent', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_Agent
        FOREIGN KEY (AgentID) REFERENCES owl.Agent(AgentConfigID) ON DELETE SET NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_AgentID')
    CREATE INDEX IX_Bot_AgentID ON owl.Bot(AgentID);
GO

IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'AgentID' AND is_nullable=1)
   OR NOT EXISTS (SELECT 1 FROM sys.foreign_keys
                  WHERE object_id=OBJECT_ID(N'owl.FK_Bot_Agent') AND delete_referential_action_desc = N'SET_NULL')
    THROW 50125, 'La migracion 125 no dejo owl.Bot.AgentID opcional con FK ON DELETE SET NULL.', 1;
GO
