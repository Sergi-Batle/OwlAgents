-- 124: owl.Bot deja de apuntar a un fichero de system prompt y referencia una skill.
-- SystemPromptPath se elimina sin trasladar datos (una ruta no identifica una owl.Skill).
-- SkillID es opcional; borrar la skill deja el bot sin skill en vez de bloquear el borrado.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.Bot', N'U') IS NULL
    THROW 50124, 'Falta owl.Bot: aplicar antes la migracion 122.', 1;
GO

IF OBJECT_ID(N'owl.Skill', N'U') IS NULL
    THROW 50124, 'Falta owl.Skill: aplicar primero el esquema de the issue tracker.', 1;
GO

IF COL_LENGTH(N'owl.Bot', N'SkillID') IS NULL
    ALTER TABLE owl.Bot ADD SkillID INT NULL;
GO

IF COL_LENGTH(N'owl.Bot', N'SystemPromptPath') IS NOT NULL
    ALTER TABLE owl.Bot DROP COLUMN SystemPromptPath;
GO

IF OBJECT_ID(N'owl.FK_Bot_Skill', N'F') IS NULL
    ALTER TABLE owl.Bot ADD CONSTRAINT FK_Bot_Skill
        FOREIGN KEY (SkillID) REFERENCES owl.Skill(SkillID) ON DELETE SET NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'IX_Bot_SkillID')
    CREATE INDEX IX_Bot_SkillID ON owl.Bot(SkillID);
GO

IF COL_LENGTH(N'owl.Bot', N'SystemPromptPath') IS NOT NULL
   OR COL_LENGTH(N'owl.Bot', N'SkillID') IS NULL
   OR OBJECT_ID(N'owl.FK_Bot_Skill', N'F') IS NULL
    THROW 50124, 'La migracion 124 no dejo owl.Bot.SkillID con su FK.', 1;
GO
