-- Passive observations from an owned provider runtime. No credentials/account queries.
IF OBJECT_ID(N'owl.AgentProviderLimits',N'U') IS NULL
CREATE TABLE owl.AgentProviderLimits (
    InternalSessionId nvarchar(50) NOT NULL CONSTRAINT PK_AgentProviderLimits PRIMARY KEY,
    PayloadJson nvarchar(max) NOT NULL,
    ObservedAt datetime2(7) NOT NULL,
    CONSTRAINT FK_AgentProviderLimits_Session FOREIGN KEY (InternalSessionId)
        REFERENCES owl.AgentSession(InternalSessionId) ON DELETE CASCADE,
    CONSTRAINT CK_AgentProviderLimits_Json CHECK (ISJSON(PayloadJson)=1)
);
GO
