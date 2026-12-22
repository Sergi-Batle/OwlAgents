-- 123: add the optional, human-readable bot name to existing deployments.
-- NVARCHAR(100) NULL preserves compatibility with previously created bots.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.Bot', N'U') IS NULL
    THROW 50123, 'Falta owl.Bot: aplicar antes la migracion 122.', 1;
GO

IF COL_LENGTH(N'owl.Bot', N'Name') IS NULL
    ALTER TABLE owl.Bot ADD Name NVARCHAR(100) NULL;
GO
