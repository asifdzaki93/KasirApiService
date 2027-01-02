using System.IO.Compression;
using System.Text;
using KasirApiService.Core.Config;
using KasirApiService.Core.Data;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using KasirApiService.Host.Services;
using KasirApiService.Host.Tray;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using QuestPDF.Infrastructure;

namespace KasirApiService.Host;

public partial class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        bool isService = args.Contains("--service", StringComparer.OrdinalIgnoreCase);
        bool isHeadless = args.Contains("--headless", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("KASIR_API_HEADLESS"), "1", StringComparison.Ordinal);

        QuestPDF.Settings.License = LicenseType.Community;

        var exeDir = SettingIniReader.GetExecutableDirectory();
        var builder = SettingIniReader.IsHostRunnerProcess()
            ? WebApplication.CreateBuilder(args)
            : WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = exeDir
            });

        if (isService)
            builder.Host.UseWindowsService();

        var apiSettings = builder.Configuration.GetSection("ApiSettings").Get<ApiSettings>() ?? new ApiSettings();

        // Jika Windows Service sudah berjalan, buka sebagai Tray Monitor agar tidak bentrok port 5050
        if (!isService && !isHeadless && Environment.UserInteractive && IsWindowsServiceRunning("KasirApiService"))
        {
            var monExt = new ExtendedSettingsStore(customPath: null, settingIniPath: null, syncWithSettingIni: false);
            var monDefaults = new EmbeddedProductImageDefaultsProvider();
            var monHttp = new SimpleHttpClientFactory();
            var monImg = new ProductImageService(monHttp, monExt, defaultsProvider: monDefaults, secretUnprotector: ExtendedSettingsStore.UnprotectSecret);
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApplicationContext(apiSettings.Port, extStore: monExt, productImages: monImg));
            return;
        }
        // Dual-stack bind (IPv4 LAN Android + 127.0.0.1 + IPv6 [::1]) agar http://localhost tidak kena jeda 2 detik
        string bindHost = apiSettings.BindAddress is "0.0.0.0" or "*" ? "*" : apiSettings.BindAddress;

        if (!isHeadless && !isService && args.Length == 0)
        {
            builder.WebHost.UseUrls($"http://{bindHost}:{apiSettings.Port}");
        }
        else if (isService || isHeadless)
        {
            if (string.IsNullOrEmpty(builder.Configuration["ASPNETCORE_URLS"]))
                builder.WebHost.UseUrls($"http://{bindHost}:{apiSettings.Port}");
        }

        builder.Services.AddSingleton(apiSettings);
        builder.Services.AddSingleton<DbOverrideStore>();
        builder.Services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var ovStore = sp.GetRequiredService<DbOverrideStore>();
            return ovStore.ResolveEffectiveSettings(cfg);
        });
        builder.Services.AddSingleton<IFirebirdDbFactory, FirebirdDbFactory>();
        builder.Services.AddSingleton<IProductImageDefaultsProvider, EmbeddedProductImageDefaultsProvider>();
        builder.Services.AddSingleton<ProductImageService>(sp => new ProductImageService(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IExtendedSettingsProvider>(),
            defaultsProvider: sp.GetRequiredService<IProductImageDefaultsProvider>(),
            secretUnprotector: ExtendedSettingsStore.UnprotectSecret));
        builder.Services.AddSingleton<MasterCatalogService>();
        builder.Services.AddSingleton<JwtAuthService>();
        builder.Services.AddSingleton<CloudflareTunnelService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudflareTunnelService>());
        builder.Services.AddSingleton<ApiSelfUpdaterService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ApiSelfUpdaterService>());
        builder.Services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var fb = sp.GetRequiredService<FirebirdSettings>();
            var ovStore = sp.GetRequiredService<DbOverrideStore>();
            var iniPath = cfg["Firebird:SettingIniPath"]
                ?? ovStore.Load()?.SettingIniPath
                ?? fb.ResolvedSettingIniPath;
            return new ExtendedSettingsStore(
                customPath: null,
                settingIniPath: iniPath,
                syncWithSettingIni: true);
        });
        builder.Services.AddSingleton<IExtendedSettingsProvider>(sp => sp.GetRequiredService<ExtendedSettingsStore>());
        builder.Services.AddSingleton<CompanyProfileService>();
        builder.Services.AddSingleton<AiConfigService>();
        builder.Services.AddSingleton<AiSkillService>();
        builder.Services.AddScoped<AiAnalystReadOnlyTools>();
        builder.Services.AddScoped<AiAnalystOrchestratorService>();
        builder.Services.AddHttpClient();
        builder.Services.AddScoped<AuthService>();
        builder.Services.AddScoped<PricingPromoService>();
        builder.Services.AddScoped<PosService>();
        builder.Services.AddScoped<InventoryPurchasingService>();
        builder.Services.AddScoped<ReportService>();
        builder.Services.AddScoped<ReportPdfService>();
        builder.Services.AddScoped<ExcelImportExportService>();

        builder.Services.AddResponseCompression(opts =>
        {
            opts.EnableForHttps = true;
            opts.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/json", "text/csv"]);
            opts.Providers.Add<BrotliCompressionProvider>();
            opts.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "Kasir API Service (SIMPOS Bridge)",
                Version = "v1",
                Description = "REST API untuk Web & Mobile yang terhubung langsung ke Firebird 2.5 DATA.FDB"
            });
            c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "Masukkan JWT token hasil POST /api/auth/login"
            });
            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
                    },
                    Array.Empty<string>()
                }
            });
        });

        builder.Services.AddCors(opt =>
        {
            opt.AddDefaultPolicy(policy =>
                policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
        });

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(opt =>
            {
                opt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = apiSettings.JwtIssuer,
                    ValidAudience = apiSettings.JwtAudience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(apiSettings.JwtSecret))
                };
            });

        builder.Services.AddAuthorization();

        var app = builder.Build();

        app.UseSwagger();
        app.UseSwaggerUI();
        app.UseResponseCompression();
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AndroidAccessMiddleware>();
        app.UseMiddleware<IdempotencyMiddleware>();
        app.MapControllers();

        // Warm-up pool koneksi Firebird & cache katalog secara non-blocking
        var warmDb = app.Services.GetRequiredService<IFirebirdDbFactory>();
        var warmCat = app.Services.GetRequiredService<MasterCatalogService>();
        _ = Task.Run(async () =>
        {
            try
            {
                await warmDb.PingAsync();
                await warmCat.GetLookupsAsync();
            }
            catch
            {
                // Jangan blok startup bila Firebird belum menyala
            }
        });

        if (!isService && !isHeadless && Environment.UserInteractive)
        {
            app.StartAsync().GetAwaiter().GetResult();
            var dbFactory = app.Services.GetRequiredService<IFirebirdDbFactory>();
            var dbOverrideStore = app.Services.GetRequiredService<DbOverrideStore>();
            var updater = app.Services.GetRequiredService<ApiSelfUpdaterService>();
            var tunnel = app.Services.GetRequiredService<CloudflareTunnelService>();
            var extStore = app.Services.GetRequiredService<ExtendedSettingsStore>();
            var productImages = app.Services.GetRequiredService<ProductImageService>();
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApplicationContext(apiSettings.Port, dbFactory, () => app.StopAsync(), () => updater.CheckAndApplyIfAvailableAsync(), tunnel, isServiceMonitor: false, dbOverrideStore: dbOverrideStore, config: app.Configuration, extStore: extStore, productImages: productImages));
        }
        else
        {
            app.Run();
        }
    }

    private static bool IsWindowsServiceRunning(string serviceName)
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(serviceName);
            return sc.Status is System.ServiceProcess.ServiceControllerStatus.Running
                or System.ServiceProcess.ServiceControllerStatus.StartPending;
        }
        catch
        {
            return false;
        }
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
