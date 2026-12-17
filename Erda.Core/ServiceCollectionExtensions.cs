using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Erda.Core.Scheduling;
using Erda.Core.Services;
using Erda.Core.Services.Seq;
using Erda.Core.Upload;
using Erda.Core.WhatsApp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Erda.Core;

/// <summary>
/// DI wiring for the host-agnostic core: configuration options, the SQLite store, the shared
/// services, and the three background workers (WhatsApp inbound, error-watch, reminders). The host
/// supplies the resolved <paramref name="dbPath"/> (it also needs it before the container exists,
/// for the SQLite config-override provider).
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddErdaCore(
        this IServiceCollection services, IConfiguration configuration, string dbPath)
    {
        // --- Options ---
        // Env vars are the single source. Required settings carry no default and are validated at
        // startup (ValidateOnStart) so a missing value stops the app with a clear, aggregated error
        // instead of failing later. Feature settings (WhatsApp, Upload, ...) are only required when
        // their Enabled switch is on — see the IValidateOptions validators below.

        // Credentials are flat env vars (OPENAI_API_KEY for transcription), so bind the config root.
        services.AddOptions<CredentialsOptions>()
            .Bind(configuration)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<ErdaOptions>()
            .Bind(configuration.GetSection(ErdaOptions.SectionName))
            .ValidateDataAnnotations()
            // ChatReasoningEffort is [Required] (handled above); also fail fast on a present-but-invalid
            // value so a typo stops the app at startup naming the key, rather than 400ing on every
            // model call later.
            .Validate(
                o => ErdaOptions.ValidReasoningEfforts.Contains(o.ChatReasoningEffort),
                $"Erda:ChatReasoningEffort must be one of: {string.Join(", ", ErdaOptions.ValidReasoningEfforts)}.")
            .ValidateOnStart();

        services.AddOptions<WhatsAppOptions>()
            .Bind(configuration.GetSection(WhatsAppOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<WhatsAppOptions>, WhatsAppOptionsValidator>();

        services.AddOptions<UploadOptions>()
            .Bind(configuration.GetSection(UploadOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<UploadOptions>, UploadOptionsValidator>();

        services.AddOptions<McpOptions>()
            .Bind(configuration.GetSection(McpOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<McpOptions>, McpOptionsValidator>();

        services.AddOptions<MailOptions>()
            .Bind(configuration.GetSection(MailOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MailOptions>, MailOptionsValidator>();

        services.AddOptions<ErrorWatchOptions>()
            .Bind(configuration.GetSection(ErrorWatchOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ErrorWatchOptions>, ErrorWatchOptionsValidator>();

        services.AddOptions<ReminderOptions>()
            .Bind(configuration.GetSection(ReminderOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ReminderOptions>, ReminderOptionsValidator>();

        services.AddOptions<AppleBridgeOptions>()
            .Bind(configuration.GetSection(AppleBridgeOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AppleBridgeOptions>, AppleBridgeOptionsValidator>();

        services.Configure<ObservabilityOptions>(configuration.GetSection(ObservabilityOptions.SectionName));
        services.Configure<SeqOptions>(configuration.GetSection(SeqOptions.SectionName));

        // --- SQLite database (all runtime state) ---
        // Consumers are singletons/background services, so they take an IDbContextFactory and open a
        // short-lived context per operation.
        services.AddDbContextFactory<ErdaDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));

        // --- Shared services ---
        services.AddSingleton<VaultService>();
        services.AddSingleton<Transcriber>();
        services.AddSingleton<ITranscriber>(sp => sp.GetRequiredService<Transcriber>());
        services.AddSingleton<PreScriptRunner>();
        services.AddSingleton<IPreScriptRunner>(sp => sp.GetRequiredService<PreScriptRunner>());
        // URL fetcher for the recipe-importer workflow (creates clients via the factory per fetch).
        services.AddHttpClient(nameof(UrlFetcher));
        services.AddSingleton<IUrlFetcher, UrlFetcher>();
        // Scryfall card resolver for the card_price tool (named client via the factory, like UrlFetcher).
        services.AddHttpClient(nameof(ScryfallClient));
        services.AddSingleton<IScryfallClient, ScryfallClient>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<CurrentTimeContext>();
        services.AddSingleton<IPromptStore, PromptStore>();
        services.AddSingleton<IActivityRecorder, ActivityRecorder>();
        // Durable archive of API-uploaded voice memos (audio + produced note) for the panel.
        services.AddSingleton<IVoiceMemoArchive, VoiceMemoArchive>();

        // --- WhatsApp channel ---
        // A whatsmeow "bridge" sidecar holds the WhatsApp socket; Erda POSTs replies to its /send and
        // drains an inbound queue. The owner whitelist + all model work stay here; the bridge relays.
        // Remembers draft commands Erda itself sends, so they can never come back as the owner's approval.
        services.AddSingleton<WhatsAppEchoGuard>();
        services.AddHttpClient<IWhatsAppSender, WhatsAppSender>();
        services.AddSingleton<WhatsAppInboundQueue>();
        services.AddSingleton<WhatsAppChannelService>();
        services.AddHostedService<WhatsAppInboundWorker>();
        services.AddHostedService<StartupNotifier>();

        // --- Apple Reminders bridge (macOS ErdaBridge app, LAN HTTP) ---
        services.AddHttpClient<IAppleBridgeClient, AppleBridgeClient>((sp, client) =>
        {
            var o = sp.GetRequiredService<IOptions<AppleBridgeOptions>>().Value;
            if (o.TimeoutSeconds > 0)
                client.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
        });

        // --- HTTP upload intake (iOS Shortcut → same voice-memo pipeline) ---
        // Saves the uploaded audio and enqueues it onto the WhatsApp inbound queue above, so the
        // worker handles it exactly like a shared Apple Voice Memo. Requires WhatsApp enabled (the
        // reply goes back over the bridge); enforced where POST /upload is mapped.
        services.AddSingleton<UploadIntake>();

        // --- Mailbox (POST /email/inbound -> mail-archive/ + Mail rows; the DB is the work queue) ---
        // The intake authenticates and stores; the wake-up signal nudges whichever background processor
        // drains pending rows, which also polls, so a lost signal only delays work. Requires WhatsApp
        // enabled; enforced where POST /email/inbound is mapped.
        services.AddSingleton<IMailDiskSpace, DriveMailDiskSpace>();
        services.AddSingleton<IMailStore, MailStore>();
        services.AddSingleton<MailWorkSignal>();
        services.AddSingleton<MailIntake>();
        // Sending: MailOutbox is the only holder of the Cloudflare client. Tools get IMailOutbox (send or
        // draft, never approve); WhatsAppChannelService gets IMailDraftApprovals for "send 1234"; the panel
        // and tools read through IMailbox, which never exposes a draft code.
        services.AddHttpClient<IMailSendClient, CloudflareMailClient>(c => c.Timeout = CloudflareMailClient.Timeout);
        services.AddSingleton<MailOutbox>();
        services.AddSingleton<IMailOutbox>(sp => sp.GetRequiredService<MailOutbox>());
        services.AddSingleton<IMailDraftApprovals>(sp => sp.GetRequiredService<MailOutbox>());
        services.AddSingleton<IMailbox, MailReader>();
        services.AddHostedService<MailMaintenance>();
        // The inbound processor (owner mail -> one fresh agent turn answered by mail; everyone else -> a
        // tool-free summary on WhatsApp). Registered only when the mailbox is on, so a disabled mailbox
        // never claims a row; it also re-checks the option itself.
        if (configuration.GetValue<bool>($"{MailOptions.SectionName}:{nameof(MailOptions.Enabled)}"))
            services.AddHostedService<MailProcessor>();

        // --- Inbox writer (MCP send_to_inbox: a new note in 1 Inbox/, no LLM) ---
        services.AddSingleton<InboxWriter>();

        // --- Error-watch scheduler (Seq -> reasoner -> WhatsApp) ---
        services.AddSingleton<ISeqClient, SeqClient>();
        services.AddSingleton<IErrorAnalyzer, ReasonerErrorAnalyzer>();
        services.AddSingleton<ErrorWatchStateStore>();
        services.AddHostedService<ErrorWatchScheduler>();

        // --- Reminder scheduler (DB row -> WhatsApp / agent prompt) ---
        services.AddSingleton<ReminderStore>();
        services.AddSingleton<ReminderStateStore>();
        services.AddSingleton<ReminderDispatcher>();
        services.AddHostedService<ReminderScheduler>();

        return services;
    }
}
