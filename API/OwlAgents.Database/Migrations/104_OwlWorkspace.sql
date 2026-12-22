-- Illustrative workspace. Adjust the root before applying this optional seed.

SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

INSERT INTO owl.AgentWorkspace (WorkspaceId, Name, RootPath)
SELECT v.WorkspaceId, v.Name, v.RootPath
FROM (VALUES (N'example', N'Example', N'C:\work\example')) AS v(WorkspaceId, Name, RootPath)
WHERE NOT EXISTS (SELECT 1 FROM owl.AgentWorkspace x WHERE x.WorkspaceId = v.WorkspaceId);

IF NOT EXISTS (SELECT 1 FROM owl.AgentWorkspace WHERE WorkspaceId = N'example' AND IsEnabled = 1)
    THROW 50104, 'La migracion 104 no dejo el workspace example habilitado en owl.AgentWorkspace.', 1;

COMMIT TRANSACTION;
GO
