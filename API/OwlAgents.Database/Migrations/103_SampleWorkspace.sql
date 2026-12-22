-- Illustrative workspace. Adjust the root before applying this optional seed.

SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

INSERT INTO owl.AgentWorkspace (WorkspaceId, Name, RootPath)
SELECT v.WorkspaceId, v.Name, v.RootPath
FROM (VALUES (N'sample', N'Sample', N'C:\work\sample')) AS v(WorkspaceId, Name, RootPath)
WHERE NOT EXISTS (SELECT 1 FROM owl.AgentWorkspace x WHERE x.WorkspaceId = v.WorkspaceId);

IF NOT EXISTS (SELECT 1 FROM owl.AgentWorkspace WHERE WorkspaceId = N'sample' AND IsEnabled = 1)
    THROW 50103, 'La migracion 103 no dejo el workspace sample habilitado en owl.AgentWorkspace.', 1;

COMMIT TRANSACTION;
GO
