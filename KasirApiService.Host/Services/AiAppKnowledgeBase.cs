using KasirApiService.Host.Controllers;

namespace KasirApiService.Host.Services;

public sealed record AppGuideTopic(
    string TopicId,
    string Title,
    string Area,
    string[] Keywords,
    string[] Steps,
    string? Shortcuts,
    AnalystActionLinkDto? ActionLink);

/// <summary>
/// Basis pengetahuan panduan penggunaan SIMPOS (BackOffice Desktop, FrontDesk Kasir,
/// serta pengaturan Printer, Logo, Backup, dan Cloudflare Tunnel).
/// </summary>
public static class AiAppKnowledgeBase
{
    public static readonly IReadOnlyList<AppGuideTopic> Topics =
    [
        new("purchase-entry",
            "Input Pembelian & Terima Barang (PO / GRN)",
            "BackOffice",
            ["pembelian", "beli", "po", "order", "grn", "kulakan", "terima barang", "input pembelian", "faktur beli", "harga jual master"],
            [
                "Buka menu **Pembelian** lalu klik tombol **Input Pembelian** (atau **Buat Order PO**).",
                "Pilih **Pemasok**, **Gudang**, dan **Cara Bayar** (Tunai/Kredit/Transfer).",
                "Scan barcode atau tekan **F10** untuk mencari barang secara cepat. Untuk menerima dari PO yang sudah ada, tekan **F6 Cari Order**.",
                "Atur Qty, Harga Beli, Diskon, Biaya Lain, dan aktifkan centang **Update harga jual master** bila ingin harga jual ikut diperbarui.",
                "Tekan **F4 Simpan Transaksi**. Setelah tersimpan, klik tombol PDF untuk melihat atau mencetak bukti PO/GRN."
            ],
            "F4 Simpan · F5 Kosongkan · F6 Cari Order PO · F10 Cari Barang · Esc Keluar",
            new AnalystActionLinkDto("Buka Input Pembelian", "purchase-entry", "receipt", "\uE8F1")),

        new("scan-faktur-ai",
            "Scan Faktur / Nota Pembelian dengan AI",
            "BackOffice",
            ["scan", "ocr", "foto nota", "upload nota", "scan faktur", "faktur ai", "nota pdf", "baca faktur"],
            [
                "Buka halaman **Input Pembelian** (atau **Input Konsinyasi** untuk nota titipan).",
                "Klik tombol biru **Scan Faktur** di sebelah tombol **Stok Min**.",
                "Pilih foto atau PDF faktur dari pemasok, lalu jalankan analisis AI untuk membaca pemasok, daftar barang, diskon, biaya lain, dan pembayaran.",
                "Periksa hasil pencocokan dengan database. Jika pemasok, kelompok, atau barang belum ada, biarkan sistem membuatkan otomatis.",
                "Klik terapkan ke keranjang lalu periksa nominal dan tekan **F4 Simpan**."
            ],
            "Tersedia di Input Pembelian (Scan Faktur) & Input Konsinyasi (Scan Nota Titipan)",
            new AnalystActionLinkDto("Buka Input Pembelian", "purchase-entry", "receipt", "\uE722")),

        new("consignment",
            "Konsinyasi (Titipan Masuk, Retur, Settlement & PDF)",
            "BackOffice",
            ["konsinyasi", "titipan", "titip", "kn", "kr", "settlement", "komisi titipan", "nota titipan", "retur konsinyasi"],
            [
                "Buka menu **Pembelian → tab Konsinyasi**.",
                "Klik **Terima Titipan** untuk membuka halaman penuh **Input Konsinyasi** (`KN`): atur pemasok, scan atau tekan **F10** (khusus barang konsinyasi), lalu atur **Hrg Titip ↔ Mk% ↔ Hrg Jual** secara dua arah.",
                "Untuk pengembalian barang titipan yang tidak laku, pilih mode **Retur Konsinyasi (`KR`)** atau klik **Muat Sisa Stok**.",
                "Untuk melihat/mencetak ulang bukti `KN`/`KR`, klik **Riwayat Bukti** di tab Konsinyasi. Untuk laporan penjualan & pelunasan konsinyasi, klik **PDF Konsinyasi**."
            ],
            "F10 Cari Khusus Barang Konsinyasi · F4 Simpan",
            new AnalystActionLinkDto("Buka Input Konsinyasi", "consignment-entry", null, "\uE7B8")),

        new("master-items",
            "Tambah / Ubah Barang, Harga, PLU & Label Barcode",
            "BackOffice",
            ["barang", "produk", "tambah barang", "ubah harga", "ganti harga", "edit harga", "harga jual", "harga beli", "modal", "plu", "barcode", "label", "price tag", "stok min", "master"],
            [
                "Buka menu **Master → tab Barang**.",
                "Untuk **menambah barang baru**, klik tombol **Tambah**, pilih Divisi/Kelompok agar nomor **PLU** otomatis rapi, isi Nama, Satuan, Harga Beli, Harga Jual, dan Stok Min/Maks.",
                "Untuk **mengubah harga atau data barang**, klik baris barang lalu klik **Edit**, ubah nilai yang diinginkan, dan klik **Simpan**.",
                "Untuk mencetak **Label Barcode / Price Tag**, centang barang yang diinginkan atau buka editor barcode barang, lalu hasil PDF langsung terbuka di **Penampil PDF Multi-Tab**."
            ],
            "Pilih banyak baris di tabel untuk aksi massal (Non Aktifkan / Set Stok Nol / Cetak Label)",
            new AnalystActionLinkDto("Buka Master Barang", "master", "items", "\uE71D")),

        new("master-partners",
            "Kelola Pemasok, Pelanggan / Member & Karyawan",
            "BackOffice",
            ["pemasok", "supplier", "pelanggan", "member", "customer", "kartu member", "karyawan", "staf", "salesman", "poin"],
            [
                "Buka menu **Master** lalu pilih tab **Pemasok**, **Pelanggan**, atau **Karyawan**.",
                "Klik **Tambah** atau **Edit** untuk mengelola data. Untuk member, Anda juga dapat mencetak **Kartu Member PDF** langsung ke Penampil PDF."
            ],
            null,
            new AnalystActionLinkDto("Buka Master Data", "master", "suppliers", "\uE716")),

        new("sales-receipts",
            "Riwayat Penjualan & Cetak Ulang Struk / Faktur / Surat Jalan",
            "BackOffice",
            ["penjualan", "riwayat jual", "struk", "cetak struk", "cetak ulang", "faktur", "surat jalan", "invoice", "ts"],
            [
                "Buka menu **Penjualan → tab Riwayat Jual**.",
                "Gunakan filter periode, pelanggan, kasir, atau metode bayar untuk menemukan nomor transaksi (`TS...`).",
                "Klik baris transaksi agar panel detail di kanan terbuka, lalu klik **Struk PDF** (80mm), **Faktur A4**, atau **Surat Jalan**.",
                "Dokumen akan langsung tampil di **Penampil PDF Multi-Tab** di dalam aplikasi."
            ],
            "Klik kanan/tombol cetak di dalam Penampil PDF untuk cetak langsung (Ctrl+P)",
            new AnalystActionLinkDto("Buka Riwayat Penjualan", "sales", "history", "\uE7BF")),

        new("sales-return",
            "Retur Penjualan (Tukar Barang / Refund)",
            "BackOffice",
            ["retur jual", "retur penjualan", "pengembalian barang", "refund", "tukar barang", "tr"],
            [
                "Cara cepat: buka **Penjualan → Riwayat Jual**, pilih transaksi asal, lalu klik tombol **Retur** di panel detail kanan.",
                "Atau buka tab **Retur Jual** untuk melihat daftar bukti retur (`TR...`) dan klik **Bukti Retur PDF** untuk mencetak ulang."
            ],
            "F4 Simpan Retur · F10 Cari Barang",
            new AnalystActionLinkDto("Buka Retur Penjualan", "sales-return", null, "\uE72B")),

        new("purchase-return",
            "Retur Pembelian ke Pemasok",
            "BackOffice",
            ["retur beli", "retur pembelian", "kembalikan ke pemasok", "rb", "pr"],
            [
                "Buka **Pembelian → Riwayat Pembelian**, pilih transaksi penerimaan asal lalu klik **Retur**, atau buka halaman **Retur Pembelian**.",
                "Tentukan qty barang yang dikembalikan dan alasan retur, lalu simpan. Setelah tersimpan, klik **Lihat / Cetak PDF** untuk bukti retur."
            ],
            null,
            new AnalystActionLinkDto("Buka Retur Pembelian", "purchase-return", null, "\uE72B")),

        new("receivables-payables",
            "Piutang Pelanggan & Hutang Pemasok (Cicilan)",
            "BackOffice",
            ["piutang", "hutang", "utang", "cicilan", "jatuh tempo", "bayar hutang", "tagih piutang", "tempo", "kredit"],
            [
                "Untuk **Piutang Pelanggan**: buka **Penjualan → tab Piutang & Cicilan**, pilih nota kredit yang belum lunas, lalu catat pembayaran cicilan.",
                "Untuk **Hutang Pemasok**: buka **Pembelian → tab Hutang & Cicilan**, pilih faktur pembelian kredit, lalu input pelunasan/cicilan.",
                "Anda juga bisa menanyakan ke Asisten AI: *Cek piutang & hutang jatuh tempo* untuk rekap cepat."
            ],
            null,
            new AnalystActionLinkDto("Buka Piutang Pelanggan", "sales", "receivables", "\uE8C7")),

        new("stock-opname",
            "Stok Opname (Fullpage) & Penyesuaian Stok",
            "BackOffice",
            ["opname", "stok opname", "so", "penyesuaian stok", "selisih stok", "stok fisik", "koreksi stok", "ubah stok", "stok minus"],
            [
                "Buka menu **Inventori**, lalu klik tombol biru **Stock Opname**.",
                "Pilih **Gudang**, lalu scan barcode atau cari barang yang dihitung fisiknya dan masukkan jumlah **Stok Fisik**.",
                "Sistem otomatis menghitung selisih (masuk/keluar) terhadap stok buku.",
                "Periksa kembali daftar lalu simpan penyesuaian. Lembar SO juga bisa dicetak langsung ke Penampil PDF."
            ],
            "F4 Simpan Opname · F10 Cari Barang",
            new AnalystActionLinkDto("Buka Stok Opname", "stock-opname", null, "\uE8FD")),

        new("inventory-mutation",
            "Stok Gudang, Kartu Stok, Mutasi Cabang & Promo",
            "BackOffice",
            ["inventori", "gudang", "kartu stok", "mutasi", "transfer stok", "promo", "diskon", "voucher"],
            [
                "Buka menu **Inventori**.",
                "Gunakan tab **Stok Gudang** untuk mengecek saldo tiap gudang, **Kartu Stok** untuk melacak riwayat keluar-masuk per item, **Mutasi Cabang** untuk kirim/terima stok antar gudang, dan **Promo / Voucher** untuk mengatur diskon."
            ],
            null,
            new AnalystActionLinkDto("Buka Inventori", "inventory", "stock", "\uE7B8")),

        new("finance-shift",
            "Keuangan: Petty Cash, Mutasi Kas, Shift & Setoran Kasir",
            "BackOffice",
            ["keuangan", "kas", "petty cash", "mutasi kas", "shift", "setoran kasir", "tutup kasir", "uang laci"],
            [
                "Buka menu **Keuangan**.",
                "Catat pengeluaran/pemasukan kecil di tab **Petty Cash**, pantau perpindahan saldo di **Mutasi Kas**, dan periksa penutupan shift di **Setoran Shift** (tersedia tombol PDF bukti setoran di tiap baris)."
            ],
            null,
            new AnalystActionLinkDto("Buka Keuangan", "finance", "cash", "\uE8C7")),

        new("reports-analytics",
            "Beranda Analitik (6 Hub Strategis) & Ekspor CSV / Laporan PDF",
            "BackOffice",
            ["beranda", "analitik", "hub", "grafik", "dashboard", "csv", "ekspor", "laporan penjualan", "laporan pembelian", "omzet", "laba rugi", "belanja"],
            [
                "Menu **Beranda** kini terbagi menjadi **6 Hub Analitik Strategis**: (1) **Penjualan & Performa Produk** (*Per Produk, Divisi, Kelompok, Detail Transaksi*), (2) **Laba, Rugi & Tren** (*Harian/Bulanan*), (3) **Waktu & Metode Bayar** (*Per Jam, Cara Bayar, Detail Kartu*), (4) **Kesehatan Stok & Restock** (*Semua, Minimum, Over, Kosong, Dead Stock, Nilai Modal, Akan Expired, Forecast*), (5) **Pembelian & Belanja Pemasok** (*Transaksi, Per Pemasok, Retur*), dan (6) **Konsinyasi & Kinerja Tim** (*Konsinyasi, Komisi Salesman*).",
                "Pada tabel **Detail Transaksi** penjualan maupun pembelian, klik panah baris (`▸`) untuk membuka **anak tabel rincian barang** langsung di bawah transaksi tersebut.",
                "Klik **Export CSV** untuk spreadsheet, atau **Laporan PDF** untuk membuka versi cetak A4 dengan filter dan urutan yang sama persis."
            ],
            null,
            new AnalystActionLinkDto("Buka Beranda Analitik", "reports", null, "\uE9D9")),

        new("pdf-reports",
            "Laporan PDF (23 Jenis Dokumen A4 Siap Cetak)",
            "BackOffice",
            ["laporan pdf", "cetak laporan", "23 laporan", "pdf laporan", "posisi stok", "dead stock", "forecast", "komisi salesman", "expired"],
            [
                "Buka menu **Laporan PDF** di sidebar kiri.",
                "Pilih jenis laporan dari dropdown (Rincian Penjualan, Laba/Rugi, Posisi Stok, Penjualan per Produk/Kelompok/Divisi/Jam/Bayar, Terlaris, Stok Min/Over/Kosong/Dead Stock, Nilai Persediaan, Komisi Salesman, Poin/Voucher, Histori Barang, Jasa/Service, Expired, Forecast, Konsinyasi).",
                "Atur rentang tanggal, divisi/kelompok, atau kata kunci pencarian lalu klik **Buat PDF**.",
                "Pilih printer tujuan dan jumlah rangkap (copies), lalu klik ikon **Cetak** atau **Simpan**."
            ],
            null,
            new AnalystActionLinkDto("Buka Laporan PDF", "pdf-reports", "sales-by-product", "\uEA90")),

        new("pdf-viewer",
            "Penampil PDF Multi-Tab (Minimalkan, Badge & Cetak Langsung)",
            "BackOffice",
            ["penampil pdf", "tab pdf", "viewer", "minimalkan", "badge pdf", "zoom pdf", "putar pdf", "rotasi", "tutup semua", "pdf"],
            [
                "Semua dokumen operasional (Struk 80mm, Faktur A4, Surat Jalan, PO/GRN, Retur, Bukti Konsinyasi, Label Barcode, Kartu Member, Setoran Kasir) terbuka otomatis di **Penampil PDF Multi-Tab** di dalam aplikasi.",
                "Klik **Minimalkan** (`Esc`) agar bisa membuka dokumen lain ke tab baru. Untuk membukanya kembali, klik **ikon PDF dengan badge angka merah** di kanan atas header halaman.",
                "Gunakan `Ctrl+Scroll` untuk zoom, tombol putar 90° untuk orientasi, dan `Ctrl+P` untuk cetak langsung ke printer yang dipilih."
            ],
            "Esc Minimalkan · Ctrl+W Tutup Tab · Ctrl+Tab Ganti Tab · Ctrl+P Cetak · Ctrl+S Simpan",
            new AnalystActionLinkDto("Buka Laporan PDF", "pdf-reports", null, "\uEA90")),

        new("store-logo",
            "Pengaturan Toko & Upload Logo Perusahaan (Header PDF/Nota)",
            "Pengaturan",
            ["logo", "upload logo", "ganti logo", "hapus logo", "profil toko", "nama toko", "alamat toko", "header pdf", "kop nota", "pengaturan toko"],
            [
                "Buka menu **Admin → tab Pengaturan Toko**.",
                "Atur Nama Toko, Alamat, Nomor Telepon, serta catatan footer struk/nota.",
                "Pada bagian **Logo Perusahaan**, klik upload untuk memilih gambar logo (PNG/JPG). Logo ini otomatis tampil seragam di seluruh header Laporan PDF dan dokumen transaksi."
            ],
            null,
            new AnalystActionLinkDto("Buka Admin & Pengaturan Toko", "admin", "settings", "\uE713")),

        new("printer-setup",
            "Pengaturan Printer (Thermal 80mm, Barcode Label & A4)",
            "Pengaturan",
            ["printer", "thermal", "80mm", "label printer", "a4", "setting printer", "pengaturan printer", "ukuran kertas", "copies", "rangkap"],
            [
                "Buka menu **Settings** di pojok kiri bawah sidebar.",
                "Pilih printer default untuk masing-masing profil: **Struk Thermal 80mm**, **Label Barcode / Price Tag**, dan **Dokumen / Laporan A4**.",
                "Penampil PDF dan Laporan PDF akan otomatis memilih printer yang sesuai jenis dokumen saat Anda menekan **Cetak**."
            ],
            null,
            new AnalystActionLinkDto("Buka Pengaturan Printer", "settings", "printer", "\uE749")),

        new("users-backup-tunnel",
            "User, Hak Akses, Backup Database & Cloudflare Tunnel",
            "Admin",
            ["user", "pengguna", "hak akses", "password", "sandi", "backup", "restore", "tunnel", "cloudflare", "windows service", "auto start", "koneksi", "server"],
            [
                "Buka menu **Admin**.",
                "Gunakan tab **User** untuk mengelola akun dan hak akses menu masing-masing karyawan.",
                "Gunakan tab **Maintenance / Backup** untuk membuat cadangan database toko secara berkala.",
                "Pada aplikasi API/Tunnel, aktifkan opsi **Install Windows Service** agar layanan API & URL Tunnel otomatis berjalan kembali saat komputer Windows dinyalakan."
            ],
            null,
            new AnalystActionLinkDto("Buka Menu Admin", "admin", "users", "\uE713")),

        new("frontdesk-pos",
            "Panduan FrontDesk (Aplikasi Kasir & Shortcut Keyboard)",
            "FrontDesk",
            ["frontdesk", "kasir", "pos", "scan barcode", "bayar", "kembalian", "pending", "recall", "laci", "drawer", "shortcut", "tombol kasir", "tukar poin", "multi qty"],
            [
                "Scan barcode langsung di kotak utama. Untuk beli banyak sekaligus ketik **`5*barcode`** lalu Enter.",
                "Tekan **`F10`** untuk membuka **Cari Barang Cepat** (tampilan 2-panel menampilkan produk terlaris & detail stok/harga).",
                "Tekan **`F2`** untuk mengubah qty atau harga item di keranjang.",
                "Tekan **`F4`** untuk membuka layar pembayaran (**Tunai** dengan hitung kembalian langsung, **Non-Tunai**, atau **Kredit**).",
                "Gunakan **`Ctrl+P`** untuk menunda (Pending) transaksi, **`Ctrl+R`** untuk memanggil kembali (Recall), **`Ctrl+L`** untuk membuka laci kasir, dan **`Ctrl+T`** untuk tukar poin member."
            ],
            "F2 Edit · F4 Bayar · F10 Cari Barang · Ctrl+P Pending · Ctrl+R Recall · Ctrl+L Laci · Ctrl+T Poin",
            new AnalystActionLinkDto("Buka Riwayat Penjualan", "sales", "history", "\uE7BF")),

        new("ai-copilot",
            "Cara Pakai Asisten AI & Panel Tanya AI Samping",
            "BackOffice",
            ["asisten ai", "tanya ai", "copilot", "ai", "drawer ai", "ctrl+shift+a", "riwayat chat", "bantuan"],
            [
                "Klik tombol **Tanya AI** di kanan atas halaman mana pun atau tekan **`Ctrl+Shift+A`** untuk membuka panel samping tanpa meninggalkan pekerjaan.",
                "Panel otomatis membaca konteks halaman atau dokumen **PDF** yang sedang terbuka (Laporan PDF maupun Penampil PDF Multi-Tab).",
                "Jika Anda bingung cara menggunakan menu tertentu, tanya langsung (mis. *\"cara atur logo\"*, *\"cara input konsinyasi\"*) dan klik **tombol aksi** di bawah jawaban untuk langsung menuju halaman tersebut.",
                "Klik ikon **Perluas** di pojok kanan atas panel untuk membuka halaman penuh **Asisten AI** lengkap dengan riwayat percakapan."
            ],
            "Ctrl+Shift+A Buka/Tutup Panel Tanya AI",
            null)
    ];

    public static IReadOnlyList<AppGuideTopic> Search(string? query, int limit = 3)
    {
        var q = (query ?? string.Empty).Trim().ToLowerInvariant();
        if (q.Length == 0)
            return Topics.Take(limit).ToList();

        var tokens = q
            .Split([' ', ',', '.', '?', '!', '/', '-', '_', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var scored = new List<(AppGuideTopic Topic, int Score)>();
        foreach (var topic in Topics)
        {
            int score = 0;
            var titleLower = topic.Title.ToLowerInvariant();
            if (q.Contains(topic.TopicId.Replace('-', ' '), StringComparison.Ordinal))
                score += 6;

            foreach (var kw in topic.Keywords)
            {
                if (q.Contains(kw, StringComparison.Ordinal))
                    score += kw.Contains(' ') ? 10 : 6;
            }

            foreach (var tok in tokens)
            {
                if (tok is "cara" or "bagaimana" or "gimana" or "dimana" or "mana" or "untuk" or "yang" or "bisa" or "mau" or "saya" or "dari" or "apa" or "ini" or "itu" or "nya" or "dan" or "atau" or "dengan" or "di" or "ke")
                    continue;
                if (titleLower.Contains(tok, StringComparison.Ordinal))
                    score += 3;
                if (topic.Keywords.Any(k => k.Contains(tok, StringComparison.Ordinal)))
                    score += 2;
            }

            if (score > 0)
                scored.Add((topic, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .Take(Math.Clamp(limit, 1, 5))
            .Select(x => x.Topic)
            .ToList();
    }
}

