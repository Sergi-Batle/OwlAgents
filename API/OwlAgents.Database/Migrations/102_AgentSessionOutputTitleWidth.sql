-- =============================================================================
-- OwlAgents migracion 102 - titulo completo de owl.AgentSessionOutput (BD OwlAgents)
-- =============================================================================
-- Title contiene texto de presentacion del proveedor, incluida la linea de comando completa de una
-- herramienta. No forma parte de ninguna clave ni indice y no tiene un limite contractual. Con
-- NVARCHAR(200), un comando legitimo abortaba todo el INSERT con el error 2628 y el runtime repetia
-- la publicacion, agotando finalmente el pool de conexiones SQL.
--
-- NVARCHAR(MAX) conserva el diagnostico completo en vez de truncarlo silenciosamente.
-- Idempotente: se puede re-ejecutar sin efecto.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 102_AgentSessionOutputTitleWidth.sql
-- =============================================================================

SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'owl.AgentSessionOutput', N'U') IS NOT NULL
   AND EXISTS (
       SELECT 1
         FROM sys.columns
        WHERE object_id = OBJECT_ID(N'owl.AgentSessionOutput')
          AND name = N'Title'
          AND max_length <> -1)
BEGIN
    ALTER TABLE owl.AgentSessionOutput ALTER COLUMN Title NVARCHAR(MAX) NULL;
END;

IF OBJECT_ID(N'owl.AgentSessionOutput', N'U') IS NOT NULL
   AND NOT EXISTS (
       SELECT 1
         FROM sys.columns
        WHERE object_id = OBJECT_ID(N'owl.AgentSessionOutput')
          AND name = N'Title'
          AND max_length = -1
          AND is_nullable = 1)
BEGIN
    THROW 50102, 'La migracion 102 no pudo convertir owl.AgentSessionOutput.Title a NVARCHAR(MAX) NULL.', 1;
END;

COMMIT TRANSACTION;
GO
