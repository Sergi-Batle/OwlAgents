# Codex thread resources

The Codex app-server adapter uses the provider protocol to read a thread and its turns. An API consumer should treat native thread IDs as opaque and should not rely on the provider's on-disk layout. OwlAgents checks the caller and workspace before importing a native session.

Use synthetic input with a disposable workspace when validating protocol changes. Run the API unit tests for the adapter, then exercise the fixture at `../OwlAgents.Tests/Fixtures/Codex/thread-resource-smoke.mjs` only against a local test process. Consult the [Codex app-server guide](https://developers.openai.com/codex/app-server/) for provider-specific behavior.
