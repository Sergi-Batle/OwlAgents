-- Validacion re-ejecutable de la fase 0 del bot WinUI 3 en OwlAgents.
-- No deja datos insertados (insercion positiva dentro de una transaccion revertida).
SET NOCOUNT ON;
GO

IF OBJECT_ID(N'owl.BotShapeType', N'U') IS NULL OR OBJECT_ID(N'owl.Bot', N'U') IS NULL
    THROW 50220, 'Faltan owl.Bot / owl.BotShapeType.', 1;
GO

IF (SELECT COUNT(*) FROM owl.BotShapeType) <> 25
    THROW 50221, 'El catalogo debe contener las 25 formas de la fuente.', 1;
GO

IF COL_LENGTH(N'owl.Bot', N'Name') IS NULL
   OR (SELECT max_length FROM sys.columns WHERE object_id=OBJECT_ID(N'owl.Bot') AND name=N'Name') <> 200
    THROW 50227, 'La columna owl.Bot.Name debe ser NVARCHAR(100).', 1;
GO

IF (SELECT COUNT(*) FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'owl.Bot') AND name IN (N'FK_Bot_Agent', N'FK_Bot_BotShapeType')
      AND is_disabled = 0 AND is_not_trusted = 0) <> 2
    THROW 50222, 'Faltan las dos FKs activas y verificadas de owl.Bot.', 1;
GO

IF (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'owl.Bot')
    AND name IN (N'IX_Bot_AgentID', N'IX_Bot_BotShapeTypeID')) <> 2
    THROW 50223, 'Faltan los indices de owl.Bot.', 1;
GO

DECLARE @agent INT = (SELECT TOP (1) AgentConfigID FROM owl.Agent ORDER BY AgentConfigID);
DECLARE @shape INT = (SELECT BotShapeTypeID FROM owl.BotShapeType WHERE Name = N'sphere');
DECLARE @skill INT = (SELECT TOP (1) SkillID FROM owl.Skill ORDER BY SkillID);
IF @agent IS NOT NULL
BEGIN
    BEGIN TRANSACTION;
    INSERT INTO owl.Bot(Name, AgentID, BotShapeTypeID, SkillID, Color)
    VALUES (N'Bot de prueba', @agent, @shape, @skill, N'#7B61FF');
    IF @@ROWCOUNT <> 1 THROW 50224, 'Fallo la insercion valida.', 1;
    ROLLBACK TRANSACTION;

    BEGIN TRY
        INSERT INTO owl.Bot(AgentID, BotShapeTypeID) VALUES (@agent, -2147483648);
        THROW 50225, 'La FK de forma no rechazo un ID invalido.', 1;
    END TRY
    BEGIN CATCH
        IF ERROR_NUMBER() <> 547 THROW;
    END CATCH;
END;

BEGIN TRY
    INSERT INTO owl.Bot(AgentID, BotShapeTypeID) VALUES (-2147483648, @shape);
    THROW 50226, 'La FK de agente no rechazo un ID invalido.', 1;
END TRY
BEGIN CATCH
    IF ERROR_NUMBER() <> 547 THROW;
END CATCH;

PRINT 'OK: 25 formas, 2 FKs, 2 indices, insercion y restricciones validadas.';
GO