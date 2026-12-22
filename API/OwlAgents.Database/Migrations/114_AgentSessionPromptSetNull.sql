-- =============================================================================
-- OwlAgents migracion 114 - FK_AgentSession_Prompt pasa a ON DELETE SET NULL (BD OwlAgents)
-- =============================================================================
-- Borrar un prompt usado alguna vez por una sesion fallaba con el error 547:
--
--   The DELETE statement conflicted with the REFERENCE constraint "FK_AgentSession_Prompt".
--   The conflict occurred in database "OwlAgents", table "owl.AgentSession", column 'PromptID'.
--
-- La FK se creo sin regla de borrado (NO ACTION), asi que cualquier prompt referenciado quedaba
-- inborrable de por vida desde el cliente. owl.AgentSession.PromptID es NULL-able y solo guarda de
-- que prompt del catalogo nacio la sesion: el texto real ya esta copiado en owl.AgentSession.Prompt
-- (NOT NULL), asi que perder el puntero no pierde informacion de la sesion.
--
-- Se alinea con owl.AgentSessionConfig.PromptID, que ya usaba ON DELETE SET NULL desde su creacion.
--
-- Uso:  sqlcmd -S localhost\SQLEXPRESS -d OwlAgents -E -i 114_AgentSessionPromptSetNull.sql
-- =============================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'owl.FK_AgentSession_Prompt', N'F') IS NOT NULL
    ALTER TABLE owl.AgentSession DROP CONSTRAINT FK_AgentSession_Prompt;
GO

ALTER TABLE owl.AgentSession ADD CONSTRAINT FK_AgentSession_Prompt
    FOREIGN KEY (PromptID) REFERENCES owl.Prompt(PromptID) ON DELETE SET NULL;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.foreign_keys
    WHERE object_id = OBJECT_ID(N'owl.FK_AgentSession_Prompt')
      AND delete_referential_action_desc = N'SET_NULL')
    THROW 50114, 'La migracion 114 no dejo FK_AgentSession_Prompt en ON DELETE SET NULL.', 1;
GO
