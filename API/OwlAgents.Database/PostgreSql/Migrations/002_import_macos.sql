-- Importacion unica y transaccional del prototipo local. Los originales se conservan para auditoria.
DO $$ BEGIN
IF to_regclass('owl."AgentProviderType"') IS NOT NULL THEN
    INSERT INTO owl.AgentProviderType(AgentProviderTypeID,Name,ProviderKey,CreateDate,ModifiedDate)
    SELECT "AgentProviderTypeID","Name","ProviderKey","CreateDate" AT TIME ZONE 'UTC',"ModifiedDate" AT TIME ZONE 'UTC' FROM owl."AgentProviderType"
    ON CONFLICT(AgentProviderTypeID) DO UPDATE SET Name=EXCLUDED.Name,ProviderKey=EXCLUDED.ProviderKey;
END IF;
IF to_regclass('owl."LlmType"') IS NOT NULL THEN
    INSERT INTO owl.LlmType(LlmTypeID,AgentProviderTypeID,Name,ModelId,ThinkingOptions,CreateDate,ModifiedDate)
    SELECT "LlmTypeID","AgentProviderTypeID","Name","ModelId","ThinkingOptions","CreateDate" AT TIME ZONE 'UTC',"ModifiedDate" AT TIME ZONE 'UTC' FROM owl."LlmType" ON CONFLICT(LlmTypeID) DO NOTHING;
END IF;
IF to_regclass('owl."Agent"') IS NOT NULL THEN
    INSERT INTO owl.Agent(AgentConfigID,LlmTypeID,Name,Description,DefaultThinking)
    SELECT "AgentConfigID","LlmTypeID","Name","Description","DefaultThinking" FROM owl."Agent" ON CONFLICT(AgentConfigID) DO NOTHING;
END IF;
IF to_regclass('owlagents_macos.sessions') IS NOT NULL THEN
    -- El prototipo instalado no contiene conversaciones. Rechazar una instalacion distinta evita
    -- ocultar sesiones que requieren conversion de sus payloads y claves de comando.
    IF EXISTS(SELECT 1 FROM owlagents_macos.sessions) THEN
        RAISE EXCEPTION 'Hay conversaciones del prototipo pendientes de conversion; se conserva todo y se cancela la migracion.';
    END IF;
    INSERT INTO owl.AgentWorkspace(WorkspaceId,Name,RootPath,AllowedProviders,MaxConcurrentSessions,IsEnabled,CreatedAt)
    SELECT workspace_id,name,root_path,array_to_string(allowed_providers,','),max_concurrent_sessions,is_enabled,created_at FROM owlagents_macos.workspaces ON CONFLICT(WorkspaceId) DO NOTHING;
END IF;
PERFORM setval(pg_get_serial_sequence('owl.agentprovidertype','agentprovidertypeid'),COALESCE((SELECT MAX(AgentProviderTypeID) FROM owl.AgentProviderType),1));
PERFORM setval(pg_get_serial_sequence('owl.llmtype','llmtypeid'),COALESCE((SELECT MAX(LlmTypeID) FROM owl.LlmType),1),EXISTS(SELECT 1 FROM owl.LlmType));
PERFORM setval(pg_get_serial_sequence('owl.agent','agentconfigid'),COALESCE((SELECT MAX(AgentConfigID) FROM owl.Agent),1),EXISTS(SELECT 1 FROM owl.Agent));
END $$;
