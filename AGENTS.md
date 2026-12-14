# ManagedCode.FreeHand

This is a C#-only .NET fork of [microsoft/FreeHand](https://github.com/microsoft/FreeHand).
Keep the MIT license and upstream attribution. Keep the source, dependencies, tests and automation specific to .NET.

- Build extensions of Microsoft.Extensions.AI and Microsoft Agent Framework. Reuse the released framework implementations for everything they support. Keep only the missing behavior here so hosts retain their native providers, sessions, tools and policies.
- Keep built-in prompts as public C# string constants in FreeHandInstructions. Keep the upstream template verbatim and free of runtime resource loading. Compose it with application instructions through HarnessAgentOptions. Verify the resulting provider requests and the opt-out path.
- Cover behavior changes with TUnit, the official SDK clients and ManagedCode.LlmTestServer. Never use live model credentials in tests. Never log credentials, authorization data or sensitive payloads.
- Keep versions centralized in Directory.Build.props and Directory.Packages.props. Release all three packages as one batch. Never push or tag without authorization.
- Commit only related changes after verification. Leave unrelated work untouched.

## Checks

```sh
dotnet build ManagedCode.FreeHand.slnx -c Release
dotnet test --solution ManagedCode.FreeHand.slnx -c Release --no-build
dotnet pack ManagedCode.FreeHand.slnx -c Release --no-build -o artifacts
```
