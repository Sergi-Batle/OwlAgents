# Offline visual metadata checks

These checks exercise the actual HTTP and server-sent events contract with an in-memory ASP.NET Core `TestServer`. They verify caller scoping, revocation, snapshot generation and revision handling, and that metadata cannot grant frame access. No external desktop client, network listener, browser, or provider CLI is used.

Run from the checkout with PowerShell 7:

```powershell
pwsh -NoProfile -File API/OwlAgents.VisualMetadata.Tests/Test-MetadataWave12.ps1 -Offline
```

The wrapper writes results to a unique temporary directory and compares source hashes before and after the run. `-Regression` additionally runs the visual API fixture.
