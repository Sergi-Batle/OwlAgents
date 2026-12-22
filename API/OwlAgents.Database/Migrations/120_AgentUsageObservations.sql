-- Additive contract: legacy observations retain their delta semantics and unknown provenance.
IF COL_LENGTH(N'owl.AgentSessionUsage', N'CounterKind') IS NULL
    ALTER TABLE owl.AgentSessionUsage ADD CounterKind nvarchar(20) NOT NULL
        CONSTRAINT DF_AgentSessionUsage_CounterKind DEFAULT N'delta';
GO
IF COL_LENGTH(N'owl.AgentSessionUsage', N'Source') IS NULL
    ALTER TABLE owl.AgentSessionUsage ADD Source nvarchar(100) NULL, ObservedAt datetime2(7) NULL,
        EventId nvarchar(128) NULL, TotalTokens bigint NULL, ContextKind nvarchar(50) NULL;
GO
IF COL_LENGTH(N'owl.AgentSessionUsage', N'CostCounterKind') IS NULL
    ALTER TABLE owl.AgentSessionUsage ADD CostCounterKind nvarchar(20) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.AgentSessionUsage') AND name=N'UX_AgentSessionUsage_Event')
    CREATE UNIQUE INDEX UX_AgentSessionUsage_Event ON owl.AgentSessionUsage(InternalSessionId,Source,EventId)
        WHERE EventId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'owl.AgentSessionUsage') AND name=N'IX_AgentSessionUsage_Session')
    CREATE INDEX IX_AgentSessionUsage_Session ON owl.AgentSessionUsage(InternalSessionId,UsageId);
GO
