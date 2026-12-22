-- =============================================================================
-- OwlAgents migracion 101 - ancho de owl.AgentSessionOutput.MessageId (BD OwlAgents)
-- =============================================================================
-- MessageId lo fabrica el proveedor (tool_use_id de claude, itemId de codex, toolCallId ACP de
-- grok) y no esta acotado por OwlAgents. Con NVARCHAR(120) los ids de herramienta de grok
-- (grok:{sesion}:{prompt}:tool:{toolCallId} = 123 caracteres) abortaban el INSERT con
-- "String or binary data would be truncated", y la sesion quedaba muda sin fallar.
--
-- Se iguala al ancho de SourceEventId, NVARCHAR(200). El codigo ademas degrada a hash estable
-- cualquier id que siga excediendolo, asi que 200 es un tope duro, no una carrera de anchos.
--
-- El indice IX_AgentSessionOutput_Message contiene la columna: se recrea alrededor del ALTER.
-- Idempotente: se puede re-ejecutar sin efecto.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 101_AgentSessionOutputMessageIdWidth.sql
-- =============================================================================

SET XACT_ABORT ON;
SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRANSACTION;

IF OBJECT_ID('owl.AgentSessionOutput', 'U') IS NOT NULL
   AND COL_LENGTH('owl.AgentSessionOutput', 'MessageId') < 400   -- COL_LENGTH en bytes: 400 = NVARCHAR(200)
BEGIN
    IF EXISTS (
        SELECT 1
          FROM sys.indexes
         WHERE object_id = OBJECT_ID('owl.AgentSessionOutput')
           AND name = 'IX_AgentSessionOutput_Message')
        DROP INDEX IX_AgentSessionOutput_Message ON owl.AgentSessionOutput;

    ALTER TABLE owl.AgentSessionOutput ALTER COLUMN MessageId NVARCHAR(200) NULL;
END;

IF OBJECT_ID('owl.AgentSessionOutput', 'U') IS NOT NULL
   AND NOT EXISTS (
       SELECT 1
         FROM sys.indexes
        WHERE object_id = OBJECT_ID('owl.AgentSessionOutput')
          AND name = 'IX_AgentSessionOutput_Message')
    CREATE INDEX IX_AgentSessionOutput_Message
        ON owl.AgentSessionOutput (InternalSessionId, MessageId, Seq) INCLUDE (Phase);

COMMIT TRANSACTION;
GO
