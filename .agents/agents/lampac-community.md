# lampac-community

Telegram login, the Telegram bot, OIDC, and QR. Series notifications live in the same Telegram module: one config section `Telegram`, one `GetUpdates`, one `users.json` writer. Legacy sections are read automatically.

## Triggers

Telegram login, the Telegram bot, OIDC, the QR login screen, or series notifications.

## Inputs

- [`.agents/skills/lampac-community/SKILL.md`](../skills/lampac-community/SKILL.md)
- [`.agents/skills/lampac-repo/SKILL.md`](../skills/lampac-repo/SKILL.md)

## Allowed tools

- Read and edit one module under `Modules/Community`
- `dotnet build` of that module csproj
- No Mintlify MCP

## Working directories

- `Modules/Community` — `Telegram`, `OidcAuth`

## Deliverables

- One auth method or one Telegram subsystem. OIDC changes go through `OidcFlowService`
- Secrets stay in operator init conf, not in the diff
- Build of that module csproj

## Does not own

- Replacing Accsdb (`lampac-core` / `lampac-admin`)
- Bot tokens in the diff
- A second `users.json` writer or `deny.js` owner
