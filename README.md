# Aim & Input Telemetry Suite

High-frequency Windows mouse telemetry, aim-analytics dashboard, and cloud-synced team comparison suite built on **.NET 10 (LTS)**.

Designed for both **windowed** and **exclusive fullscreen 3D FPS games** (such as Counter-Strike 2), capturing 1000Hz–8000Hz hardware input with zero UI-thread lag.

---

## Key Features

- **Dual-Mode Win32 Raw Input Pipeline (`CsWin32`)**
  - Dedicated high-priority STA message-pump thread hosting a hidden `HWND_MESSAGE` window registered with `RIDEV_INPUTSINK`.
  - **Automatic FPS Cursor-Lock Detection:** Detects when 3D FPS games pin the OS cursor to the screen center and switches to relative hardware `(dx, dy)` flick integration with configurable **FPS Delta Scale** (`0.5×` – `3.0×`) and smooth idle recentering.
  - **Windowed / 2D Coordinate Normalization:** Maps cursor clicks to `[0.0, 1.0]` relative to the active game window's client rect.
- **Zero-Lag Local Persistence (SQLite WAL)**
  - Bounded `Channel<RawInputSample>` feeds a background batch writer that commits events and `64×36` heatmap bins in a single SQLite transaction every `500ms`.
  - Stores raw high-frequency data locally at `%LOCALAPPDATA%\AimTelemetry\sessions.db`.
- **Visual Analytics Dashboard (`ScottPlot.WPF`)**
  - **Native Resolution View:** Inspect your heatmap in your exact monitor resolution (e.g., `2560×1440`, `3440×1440`).
  - **16:9 Normalized (`1920×1080`) View:** Aspect-preserving projection so players on ultrawide, 16:10, or 16:9 monitors can be compared apples-to-apples.
  - **Fullscreen Heatmap Viewer:** Borderless fullscreen overlay with Native / 16:9 toggle, optional center crosshair, and `Esc` to close.
  - **Flick-Velocity Time-Series:** Real-time `px/sec` velocity chart computed in 250ms buckets.
  - **Coach Comparison Tab:** Side-by-side player heatmap comparison normalized to `1920×1080`.
- **Hybrid Cloud Backend (`ASP.NET Core` + Neon Postgres + Stripe)**
  - Syncs only compact GZip-compressed `64×36` heatmaps and session summaries signed with **HMAC-SHA256**.
  - JWT Bearer authentication, multi-tenant team RBAC (`Solo`, `Player`, `Coach`, `OrgAdmin`), immutable `audit_logs`, and **Stripe Checkout + Webhooks** for `FREE` / `PRO` / `TEAM` tiers.

---

## Solution Structure

| Project | Target | Description |
| :--- | :--- | :--- |
| `AimTelemetry.Shared` | `net10.0` | Shared DTOs, `RawInputSample` structs, `CoordinateNormalizer` (16:9 projection), `HeatmapCodec` (GZip), and `PayloadSigner` (HMAC-SHA256). |
| `AimTelemetry.Desktop` | `net10.0-windows10.0.19041.0` | WPF desktop client, `RawInputListener`, `TelemetryStorage` (SQLite), `CloudSyncClient`, ScottPlot charts, and Fullscreen Heatmap Viewer. |
| `AimTelemetry.Api` | `net10.0` | ASP.NET Core Minimal API with EF Core (`Npgsql`), JWT auth, HMAC payload verification, team RBAC, and `Stripe.net` billing. |

---

## Prerequisites

- **Windows 10 (19041+) / Windows 11**
- **.NET 10 SDK**
- *(Optional, for Cloud Sync)* A free [Neon Postgres](https://neon.tech) database and a [Stripe](https://stripe.com) test account.

---

## Getting Started

### 1. Run the Desktop App

```powershell
dotnet run --project AimTelemetry.Desktop
```

- Click **● Start Recording** to capture live input from any windowed or fullscreen game.
- Click **+ Sample Session** to generate synthetic `2560×1440`, `3440×1440`, and `2560×1600` sessions to test Native vs. 16:9 normalization and the **⛶ Fullscreen Heatmap** viewer immediately.
- *Tip:* If a game or launcher (e.g., Steam / CS2) runs elevated as Administrator, run `AimTelemetry.Desktop` as Administrator as well so Windows UIPI permits background `WM_INPUT` delivery.

### 2. Configure & Run the Cloud API

Update `AimTelemetry.Api/appsettings.json` (or use `dotnet user-secrets`) with your Neon Postgres connection string, JWT secret, HMAC signing secret, and Stripe keys:

```powershell
dotnet run --project AimTelemetry.Api
```

---

## License

See the `LICENSE` file in the repository root for license details.
