---
name: lampac-community
description: >-
  Works on Lampac community auth: Telegram login, the Telegram bot, OIDC, QR,
  and series notifications. Use for Modules/Community, Telegram, OidcAuth, or
  the Telegram gate.
---

# Lampac community auth

Read [lampac-repo](../lampac-repo/SKILL.md) first. Pair with [`.cursor/agents/lampac-community.md`](../../../.cursor/agents/lampac-community.md). Role card: [`.agents/agents/lampac-community.md`](../../agents/lampac-community.md).

## Layout

| Path | Role |
| ------ | ------ |
| `Modules/Community/Telegram/` | QR login by device UID, bot, and series notifications |
| `Modules/Community/OidcAuth/` | OIDC authorize and code exchange |

Telegram has one config section, `Telegram`. It has one `GetUpdates` loop, one root `users.json` writer in `Auth/AccsdbSync.cs`, and one generated `plugins/override/deny.js`.

`Telegram` is listed in `BaseModule.SkipModules`, so the module is not compiled unless the operator removes the name or overrides the list. `"enable": true` in `manifest.json` only makes that possible; it is not a runtime switch. `Telegram.enable` in the operator config is the runtime switch.

OIDC redirect and token exchange already live in `OidcAuth/Services/OidcFlowService.cs`. Extend that type. Do not add a second OIDC client.

## Workflow

1. Pick one auth method or one Telegram subsystem. Read its `ModInit.cs` and the service it calls.
2. Secrets stay in init conf. Source gets empty placeholders only.
3. Build that module’s csproj.

## Current shape

OIDC URL building and code exchange are `OidcAuth/Services/OidcFlowService.cs` (`BuildAuthorizeUrl`, `ExchangeCodeAsync`). Telegram login, the bot, QR, and notifications are one project. Legacy sections `TelegramAuth`, `TelegramAuthBot`, `QRAuthBot`, `DenyPage`, `SeriesNotify`, and `LampaWeb.telegramAuthGate` are read in `ModInit.cs`; keep that mapping. Do not reintroduce separate bots or a second `users.json` writer.

## Review pass

Read the login flow end to end (start, callback, session). Check the state/nonce on OIDC, that bot tokens are not logged, and that a failed provider does not mark the user logged in. On Telegram, check one `GetUpdates` loop, one root `users.json` writer, and explicit `deny.js` ownership between `Telegram` and `OidcAuth`.

## Do not

- Replace accsdb. These modules plug into the existing user model.
- Commit bot tokens.
- Add a second long-polling bot or a second `users.json` writer.
