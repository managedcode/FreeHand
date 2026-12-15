# ManagedCode.FreeHand

This is a C#-only .NET fork of [microsoft/FreeHand](https://github.com/microsoft/FreeHand).
Keep the MIT license and upstream attribution. Keep the source, dependencies, tests and automation specific to .NET.

- Build extensions of Microsoft.Extensions.AI and Microsoft Agent Framework. Reuse the released framework implementations for everything they support. Keep only the missing behavior here so hosts retain their native providers, sessions, tools and policies.
- Before writing a mechanism, check MAF, MEAI and the ManagedCode libraries (FileContext, DataContext, MCPGateway, Storage, LlmTestServer) and use the one that already does it. Delete FreeHand code that duplicates them, and fix a missing capability in the owning ManagedCode repository (creator correction 2026-12-15: C# already has MAF and MEAI, do not duplicate their code).
- Depend only on abstractions (interfaces or abstract framework types such as AgentFileStore, CompactionStrategy and IRequestPolicy) and let the host supply the implementation, so any implementation can be replaced (creator correction 2026-12-15).
- Keep built-in prompts as public C# string constants in FreeHandInstructions. Keep the upstream template verbatim and free of runtime resource loading. Compose it with application instructions through HarnessAgentOptions. Verify the resulting provider requests and the opt-out path.
- Cover behavior changes with TUnit, the official SDK clients and ManagedCode.LlmTestServer. Verify prompt-cache behavior through LlmTestServer's reported cached tokens. Never use live model credentials in tests. Never log credentials, authorization data or sensitive payloads.
- Keep versions centralized in Directory.Build.props and Directory.Packages.props. Release all three packages as one batch. Never push or tag without authorization.
- Commit only related changes after verification. Leave unrelated work untouched.

## Checks

```sh
dotnet build ManagedCode.FreeHand.slnx -c Release
dotnet test --solution ManagedCode.FreeHand.slnx -c Release --no-build
dotnet pack ManagedCode.FreeHand.slnx -c Release --no-build -o artifacts
```
