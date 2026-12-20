# SIMPOS Cloudflare Auto-Tunnel Provisioner

Worker gratis di akun Cloudflare Anda agar `KasirApiService.exe` di PC customer bisa otomatis membuat subdomain sesuai `SETING.NAMA_PERUSAHAAN` (dengan urutan `-2`, `-3`, dst. jika nama sama) **tanpa menaruh API Token Cloudflare di PC customer**.

## Worker Aktif

| Item | Nilai |
| --- | --- |
| **Health Check** | `https://simpos-tunnel-provisioner.kasirvipofficial.workers.dev/health` |
| **Provision URL (isi di Tray)** | `https://simpos-tunnel-provisioner.kasirvipofficial.workers.dev/register` |
| **Base Domain** | `sarungtambalan.my.id` |
| **Zone ID** | `ca04b6b5e9207075591f9a772a174fcf` |
| **Account ID** | `f8657947dd6a84828084d219ceda0596` |

> **Penting (Keamanan):** Jangan menulis `CF_API_TOKEN` ke file yang di-commit ke Git. Simpan `CF_API_TOKEN` hanya sebagai **Cloudflare Worker Secret**. Untuk tahap testing, `ProvisionUrl` dan `ProvisionKey` sudah diisi default di `CloudflareTunnelService.cs` dan `appsettings.json` — **wajib ganti/rotate `PROVISION_KEY` dan kosongkan default sebelum rilis produksi**.

## Konfigurasi di `KasirApiService.exe`

1. Jalankan `KasirApiService.exe`.
2. Klik kanan ikon System Tray → **Pengaturan Tunnel Cloudflare...** (atau klik tombol **Atur Tunnel** dari jendela Status & QR Pairing).
3. Centang **Aktifkan Auto-Tunnel Cloudflare saat API berjalan**.
4. Isi:
   - **Provision URL (Cloudflare Worker)**:
     ```
     https://simpos-tunnel-provisioner.kasirvipofficial.workers.dev/register
     ```
   - **Provision Key**: *(isi nilai secret `PROVISION_KEY` Anda)*
5. Klik **Simpan & Terapkan**.
   - Untuk toko `MARIZ`, subdomain otomatis akan dibuat sebagai `https://mariz.sarungtambalan.my.id` (dan `-2`, `-3`, dst. jika ada nama toko sama).

> **Catatan URL:** Field **Provision URL** wajib berakhiran `/register`.

## Izin API Token Cloudflare (Minimal)

Saat membuat/edit API Token di Cloudflare Dashboard → *API Tokens*:

| Scope | Permission | Level | Resource |
| --- | --- | --- | --- |
| **Account** | Cloudflare Tunnel | **Edit** | Akun Cloudflare Anda |
| **Account** | Workers Scripts | **Edit** | Akun Cloudflare Anda |
| **Zone** | Zone | **Read** | Specific zone: `sarungtambalan.my.id` |
| **Zone** | DNS | **Edit** | Specific zone: `sarungtambalan.my.id` |

## Deploy / Update via PowerShell

```powershell
cd "d:\Program Files (x86)\Software Kasir\KasirApiService\cloudflare-provisioner"

# Opsional: set token & account di sesi PowerShell (tanpa menyimpan di file)
$env:CLOUDFLARE_API_TOKEN = "<API_TOKEN_ANDA>"
$env:CLOUDFLARE_ACCOUNT_ID = "f8657947dd6a84828084d219ceda0596"

# Deploy Worker
npx --yes wrangler deploy

# Upload / update secrets di Cloudflare
npx --yes wrangler secret put CF_ACCOUNT_ID
npx --yes wrangler secret put CF_ZONE_ID
npx --yes wrangler secret put CF_API_TOKEN
npx --yes wrangler secret put PROVISION_KEY
```

### Rotate / Ganti API Token

Jika API Token di-roll di dashboard Cloudflare, cukup perbarui secret `CF_API_TOKEN`:

```powershell
cd "d:\Program Files (x86)\Software Kasir\KasirApiService\cloudflare-provisioner"
npx --yes wrangler secret put CF_API_TOKEN
```

### Custom Domain (Opsional)

Jika ingin memakai `https://provision.sarungtambalan.my.id/register` alih-alih `*.workers.dev`:
1. Buka Cloudflare Dashboard → *Workers & Pages → simpos-tunnel-provisioner → Settings → Domains & Routes*.
2. Tambahkan custom domain `provision.sarungtambalan.my.id`.
3. Ubah **Provision URL** di System Tray menjadi `https://provision.sarungtambalan.my.id/register`.

### Verifikasi Cepat

```powershell
# Harus mengembalikan { "ok": true, "service": "simpos-tunnel-provisioner" }
Invoke-RestMethod "https://simpos-tunnel-provisioner.kasirvipofficial.workers.dev/health"
```

