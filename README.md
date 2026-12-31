# Kasir API Service (SIMPOS Bridge)

![Version](https://img.shields.io/badge/version-1.3.0-blue)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6)
![Framework](https://img.shields.io/badge/.NET-8.0%20%7C%20ASP.NET%20Core-512BD4)
![Database](https://img.shields.io/badge/database-Firebird%202.5-E05D44)

Layanan REST API berkinerja tinggi berbasis **ASP.NET Core (.NET 8)** yang menjembatani seluruh aplikasi klien **SIMPOS** (Desktop BackOffice, FrontDesk POS, dan Android) langsung ke database **Firebird 2.5 (`DATA.FDB`)** dengan kompatibilitas penuh terhadap `KASIR.exe`.

---

## Ekosistem SIMPOS

| Komponen | Repository | Deskripsi |
| --- | --- | --- |
| **API Service** | [asifdzaki93/KasirApiService](https://github.com/asifdzaki93/KasirApiService) | Backend REST API bridge ke Firebird 2.5 (`DATA.FDB`), PDF, AI proxy, & Tunnel |
| **BackOffice Desktop** | [asifdzaki93/BackOffice](https://github.com/asifdzaki93/BackOffice) | Manajemen master data, pembelian, inventori, analitik, PDF, & Utility (WinUI 3) |
| **FrontDesk POS** | [asifdzaki93/FrontDesk](https://github.com/asifdzaki93/FrontDesk) | Aplikasi kasir *keyboard-first*, multi-payment, & cetak thermal ESC/POS (WinUI 3) |
| **BackOffice Android** | [asifdzaki93/BackOffice-Android](https://github.com/asifdzaki93/BackOffice-Android) | Aplikasi monitoring, master, pembelian, & scanner barcode mobile (Compose) |

---

## Fitur Utama

- **Bridge Firebird 2.5 Penuh (`KASIR.exe` Parity):** Endpoint REST lengkap untuk autentikasi JWT & hak akses 152 menu (`USR_MENU`), Master Data (+ penomoran otomatis `MasterCodeGenerator`), POS, Pembelian/PO/Konsinyasi/Hutang, Inventori/Opname, Kas/Setoran Kasir, Analitik, dan Utility.
- **Resolusi Path Portable Lintas Drive & Windows Service:**
  - Otomatis menemukan `Setting.ini` dan `DATA.FDB` di drive mana pun (`C:`, `D:`, `E:`, subfolder `Api\`, mode `Lokal` maupun host Firebird remote), tidak tertipu `WorkingDirectory = C:\Windows\System32`.
  - Fallback otomatis ke folder *writable* `%ProgramData%\KasirApiService\` bila folder instalasi `Program Files` bersifat *read-only*.
  - Pencarian dinamis `gbak.exe` (Registry & seluruh drive) untuk backup database.
- **Tray App & Pengaturan DB Interaktif (`DatabaseConfigForm`):**
  - Status kesehatan, informasi path `DB` & `Setting.ini`, serta **QR Pairing** untuk aplikasi Android.
  - **Auto-popup** saat koneksi Firebird gagal pada startup (mode interaktif).
  - Tombol **`Atur DB & INI`**, Browse file, **Deteksi Otomatis**, **Uji Koneksi**, dan opsi sinkronisasi ke `[PathLoc]` di `Setting.ini`.
  - Didukung penuh di **mode Windows Service Monitor** melalui endpoint loopback-only (`GET/PUT /api/admin/db-config`, `POST /test`, `POST /auto-detect`) yang menolak akses LAN/Cloudflare Tunnel (`403 Forbidden`).
- **Sinkronisasi `SETING` & `Setting.ini`:** `ExtendedSettingsStore` menyimpan pengaturan tambahan tanpa mengubah skema `DATA.FDB` serta menyinkronkan flag `[Application]` ke `Setting.ini` secara aman.
- **Cloudflare Auto-Tunnel:** Akses jarak jauh aman untuk Android/BackOffice tanpa port forwarding router, lengkap dengan auto-download `cloudflared.exe` dan *token* terenkripsi DPAPI.
- **Proxy AI Terpusat & Analis Data:** API Key AI (Sumopod & Tavily) disimpan terenkripsi DPAPI di server; mendukung *read-only analytics tools*, OCR scan faktur pembelian, & *knowledge base* aplikasi.
- **Laporan PDF & Excel 8-Sheet:** Mesin PDF berbasis **QuestPDF** (laporan analitik, struk, surat jalan, faktur, kartu member, label barcode) serta ekspor/impor Excel (*Safe Upsert*).
- **Self-Updater Aman:** Pengecekan rilis GitHub berkala dengan verifikasi **SHA-256** dan *auto-rollback* bila health check gagal.

---

## Struktur Proyek (`KasirApiService.sln`)

```text
KasirApiService/
├── KasirApiService.Core/     # Config (SettingIniReader, SyncHelper), FirebirdDbFactory, Services, Reports (QuestPDF)
├── KasirApiService.Host/     # ASP.NET Core Host, Controllers, Security (JWT/RBAC), Services, Tray App
├── KasirApiService.Tests/    # Unit & Integration Tests xUnit (87 test)
├── cloudflare-provisioner/   # Cloudflare Worker untuk auto-provisioning subdomain tunnel
└── scripts/release.ps1       # Skrip publish single-file win-x64 + checksum SHA-256
```

---

## Prioritas Resolusi Database & `Setting.ini`

1. **`appsettings.json` / Environment Variables** (`Firebird:SettingIniPath`, `Firebird:DatabaseLoc`, `Firebird:ComputerName`, `Firebird:Port`)
2. **Override Teknisi** (`%ProgramData%\KasirApiService\db_override.json` — diatur melalui Tray `DatabaseConfigForm`)
3. **`Setting.ini`** (dicari di env `KASIR_SETTING_INI`, walk-up 3 parent dari folder `.exe`, Registry Uninstall, lalu scan seluruh drive tetap)
4. **Auto-Discover `*.fdb`** di `<installRoot>\_data\` (termasuk 1 level subfolder, mengabaikan file backup/temp)

---

## Menjalankan Aplikasi

```powershell
# Mode interaktif (System Tray + QR Pairing + Form DB)
.\KasirApiService.exe

# Mode headless (tanpa UI tray)
.\KasirApiService.exe --headless

# Mode Windows Service (otomatis jalan saat boot, dapat dipasang dari menu Tray)
.\KasirApiService.exe --service
```

Endpoint diagnostik & dokumentasi (default port `5050`):
- **Health Check:** `GET http://localhost:5050/api/app/health` *(mengembalikan versi API, Firebird, `settingIniPath`, `installRoot`, `database`, dan `databaseSource`)*
- **Swagger UI:** `http://localhost:5050/swagger`

---

## Build, Pengujian & Rilis

```powershell
# Jalankan seluruh unit & integration test
dotnet test KasirApiService.Tests\KasirApiService.Tests.csproj --nologo

# Build paket single-file Release win-x64 di folder _releases\
.\scripts\release.ps1 -Version "1.3.0"

# Sekaligus unggah ke GitHub Release
.\scripts\release.ps1 -Version "1.3.0" -Upload
```

Unduh rilis terbaru di halaman [Releases](https://github.com/asifdzaki93/KasirApiService/releases).

---

## Keamanan

- Jangan pernah meng-commit `JwtSecret` produksi, file `db_override.json`, `ai_config.json`, `tunnel-state.json`, atau database produksi `DATA.FDB`.
- Endpoint `/api/admin/db-config` dibatasi ketat hanya untuk permintaan loopback lokal (`127.0.0.1` / `::1`) tanpa header proxy eksternal.

