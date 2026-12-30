# Contributing to AI Quota Widget

Adding a new AI provider (e.g., Cursor, GitHub Copilot, Windsurf, Gemini CLI) requires just **one new file** and **one registration line**.

## How to Add a Provider

1. Create `Providers/<YourService>Provider.cs` implementing `IUsageProvider`:
   - `IsAvailable()`: Return `true` when the CLI or local credential file exists on the user's machine.
   - `CreatePlaceholders()`: Return the card metadata (`Id`, `DisplayName`, `OuterColorHex`, `InnerColorHex`).
   - `FetchAsync(CancellationToken ct)`: Perform a **strictly read-only** quota check and populate `Weekly` / `FiveHour` remaining percentages and `ResetAt` timestamps.
   - `TryLaunchLogin(...)`: Launch the tool's official CLI login command (or return helpful install instructions).
2. Register your provider in `Services/UsageFetcher.cs` (`Providers = [ ... ]`).
3. Build locally on Windows with .NET 8 SDK:
   ```powershell
   dotnet build -c Release
   ```

## Security & Privacy Rules for PRs
- **Read-only only**: Never modify, overwrite, or refresh another application's credential files.
- **No telemetry or third-party servers**: Requests must only go to the official provider's own endpoint or local CLI.
- **No embedded client secrets**: Do not hardcode OAuth client IDs/secrets belonging to other applications.
