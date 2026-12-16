using System.Text.RegularExpressions;
using Humanizer;
using Humanizer.Bytes;
using Microsoft.Extensions.Logging;
using Refit;
using Spectre.Console;
using Spectre.Console.Cli;
using Webion.IIS.Cli.Branches.Services.Build;
using Webion.IIS.Cli.Core;
using Webion.IIS.Cli.Helpers.Progress;
using Webion.IIS.Cli.Settings;
using Webion.IIS.Cli.Ui;
using Webion.IIS.Cli.Ui.Errors;
using Webion.IIS.Client;

namespace Webion.IIS.Cli.Branches.Services.Deploy;

public sealed class DeployCommand : AsyncCommand<DeployCommandSettings>
{
    private readonly IIISDaemonClient _iis;
    private readonly ICliApplicationLifetime _lifetime;
    private readonly ILogger<DeployCommand> _logger;
    private readonly ServiceBuilder _serviceBuilder;

    /// <summary>
    /// Room for the multipart headers wrapped around the zip in the deploy request.
    /// </summary>
    private const long MultipartOverheadBytes = 16 * 1024;

    private static readonly TimeSpan ServiceCommandTimeout = TimeSpan.FromSeconds(100);

    /// <summary>
    /// True once the whole bundle has been sent to the daemon.
    /// </summary>
    private bool _bundleSent;

    public DeployCommand(IIISDaemonClient iis, ICliApplicationLifetime lifetime, ILogger<DeployCommand> logger, ServiceBuilder serviceBuilder)
    {
        _iis = iis;
        _lifetime = lifetime;
        _logger = logger;
        _serviceBuilder = serviceBuilder;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, DeployCommandSettings settings)
    {
        var service = await DeploySettings.GetServiceFromFileAsync(
            path: settings.SettingsFile ?? "deploy.yml",
            serviceName: settings.ServiceName,
            cancellationToken: _lifetime.CancellationToken
        );
        
        if (service is null)
        {
            AnsiConsole.MarkupLine(Msg.Err("Service not configured"));
            return 1;
        }

        var env = service.GetEnvironment(settings.Env);
        if (env.IsProduction)
        {
            var commit = AnsiConsole.Confirm(
                prompt: Msg.Ask("Deploy to production"),
                defaultValue: false
            );

            if (!commit)
                return 0;
        }

        if (settings.Build)
        {
            var buildResult = await _serviceBuilder.BuildAsync(service, env);
            if (buildResult != 0)
                return buildResult;

            AnsiConsole.WriteLine();
        }
        
        if (!Directory.Exists(service.BundleDir))
        {
            AnsiConsole.MarkupLine(Msg.Err($"Bundle directory {service.BundleDir} does not exist"));
            return -1;
        }
        
        if (!Directory.EnumerateFileSystemEntries(service.BundleDir).Any())
        {
            AnsiConsole.MarkupLine(Msg.Err($"Bundle directory {service.BundleDir} is empty"));
            return -1;
        }
        
        _iis.BaseAddress = env.DaemonAddress;

        // Each call below has its own timeout (see ServiceCommandTimeout and upload_timeout_seconds),
        // so the 100 s HttpClient default must not cut off large bundle uploads.
        _iis.Timeout = Timeout.InfiniteTimeSpan;

        // The bundle is built and checked before the service is stopped,
        // so a bundle that cannot be deployed never takes the service down.
        var ignores = await GetIgnoresAsync(service, settings);
        using var bundle = AnsiConsole.Status().Start("Preparing bundle",
            _ => DeployBundle.Create(service.BundleDir, ignores, _logger)
        );

        AnsiConsole.MarkupLine(Msg.Ok($"Bundle ready ({FormatBytes(bundle.Length)})"));

        if (env.MaxBundleSize > 0 && bundle.Length + MultipartOverheadBytes > env.MaxBundleSize)
        {
            AnsiConsole.MarkupLine(Msg.Err(
                $"Bundle is {FormatBytes(bundle.Length)}, the daemon accepts at most {FormatBytes(env.MaxBundleSize)}. Service not stopped."
            ));
            AnsiConsole.MarkupLine(Msg.Line("Reduce the bundle (see the ignore file) or raise max_bundle_size if the daemon allows it."));
            return -1;
        }

        var stopResult = await AnsiConsole.Status().StartAsync("Stopping service", 
            async _ => await StopAsync(env)
        );
        
        if (stopResult != 0)
            return stopResult;

        int uploadResult;
        var daemonResponded = false;
        try
        {
            uploadResult = await AnsiConsole.Progress()
                .Columns([
                    new SpinnerColumn(),
                    new TaskDescriptionColumn(),
                    new DownloadedColumn(),
                    new PercentageColumn(),
                    new ElapsedTimeColumn(),
                    new TransferSpeedColumn(),
                ])
                .StartAsync(async ctx => await UploadAsync(settings, bundle, ctx, env));

            daemonResponded = true;
        }
        catch (OperationCanceledException) when (_lifetime.CancellationToken.IsCancellationRequested)
        {
            AnsiConsole.MarkupLine(Msg.Err("Upload cancelled"));
            uploadResult = -1;
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine(Msg.Err($"Upload timed out after {env.UploadTimeoutSeconds}s (upload_timeout_seconds)"));
            uploadResult = -1;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Upload failed");
            AnsiConsole.MarkupLine(Msg.Err($"Upload failed: {Markup.Escape(e.Message)}"));
            uploadResult = -1;
        }

        if (uploadResult != 0 && !daemonResponded && _bundleSent)
        {
            // The daemon received the whole bundle and may still be extracting it:
            // starting the app now could lock files and break the extraction.
            AnsiConsole.MarkupLine(Msg.Warn("The bundle was fully sent but the daemon did not answer: it may still be extracting it."));
            AnsiConsole.MarkupLine(Msg.Warn("Service not restarted. Check the remote app, then run: wid services start"));
            return uploadResult;
        }

        if (uploadResult != 0)
        {
            await RestartAfterFailedUploadAsync(env, settings.ForceDelete);
            return uploadResult;
        }

        return await AnsiConsole.Status().StartAsync("Starting service",
            async _ => await StartAsync(env, _lifetime.CancellationToken)
        );
    }


    private async Task<int> StopAsync(EnvironmentSettings env)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.CancellationToken);
        cts.CancelAfter(ServiceCommandTimeout);

        var stopResponse = await _iis.Applications.StopAsync(env.SiteId, env.AppId, cts.Token);
        if (!stopResponse.IsSuccessStatusCode)
        {
            AnsiConsole.Write(ApiErrorControl.From(stopResponse));
            return -1;
        }

        AnsiConsole.MarkupLine(Msg.Ok("Service stopped"));
        return 0;
    }
    
    private async Task<int> StartAsync(EnvironmentSettings env, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ServiceCommandTimeout);

        var startResponse = await _iis.Applications.StartAsync(env.SiteId, env.AppId, cts.Token);
        if (!startResponse.IsSuccessStatusCode)
        {
            AnsiConsole.Write(ApiErrorControl.From(startResponse));
            return -1;
        }

        AnsiConsole.MarkupLine(Msg.Ok("Service started"));
        return 0;
    }

    /// <summary>
    /// Restarts the service after a failed upload, so a failed deploy does not leave it down.
    /// It does not use the CLI cancellation token: the restart must run even after Ctrl+C.
    /// </summary>
    private async Task RestartAfterFailedUploadAsync(EnvironmentSettings env, bool forceDelete)
    {
        AnsiConsole.MarkupLine(Msg.Warn("Deploy failed, restarting the service with the files currently on the server"));
        if (forceDelete)
            AnsiConsole.MarkupLine(Msg.Warn("--force-delete was set: the remote app may be empty or partially deployed"));

        try
        {
            var startResult = await AnsiConsole.Status().StartAsync("Restarting service",
                async _ => await StartAsync(env, CancellationToken.None)
            );

            if (startResult != 0)
                AnsiConsole.MarkupLine(Msg.Err("Could not restart the service, start it manually"));
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Restart failed");
            AnsiConsole.MarkupLine(Msg.Err($"Could not restart the service, start it manually: {Markup.Escape(e.Message)}"));
        }
    }
    
    private async Task<int> UploadAsync(
        DeployCommandSettings settings,
        DeployBundle bundle,
        ProgressContext ctx,
        EnvironmentSettings env
    )
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(env.UploadTimeoutSeconds));

        await using var stream = File.OpenRead(bundle.ZipPath);

        var uploadTask = ctx.AddTask("Uploading bundle", maxValue: stream.Length);
        var unzipTask = ctx
            .AddTask("Unzipping files", autoStart: false, maxValue: stream.Length)
            .IsIndeterminate();
        
        await using var progress = new ProgressStream(stream);
        using var _ = progress.OnRead.Subscribe(e =>
        {
            uploadTask.Increment(e.BytesRead);
            if (uploadTask.IsFinished)
            {
                _bundleSent = true;
                uploadTask.StopTask();
                unzipTask.StartTask();
            }
        });
        
        var deployResponse =  await _iis.Applications.DeployAsync(
            siteId: env.SiteId,
            appId: env.AppId,
            forceDelete: settings.ForceDelete,
            bundle: new StreamPart(progress, "bundle.zip"),
            cancellationToken: cts.Token
        );
        
        unzipTask.StopTask();
        
        if (!deployResponse.IsSuccessStatusCode)
        {
            AnsiConsole.Write(ApiErrorControl.From(deployResponse));
            AnsiConsole.WriteLine();
            return -1;
        }
        
        return 0;
    }

    private static string FormatBytes(long bytes)
    {
        return ByteSize.FromBytes(bytes).Humanize("0.##");
    }

    private async Task<List<Regex>> GetIgnoresAsync(ServiceSettings service, DeployCommandSettings settings)
    {
        if (settings.NoIgnore)
        {
            AnsiConsole.MarkupLine(Msg.Line("Skipping ignore file"));
            return [];
        }
        
        _logger.LogDebug("Searching ignore file {IgnoreFile}", service.IgnoreFile);
        if (!File.Exists(service.IgnoreFile))
        {
            _logger.LogDebug("Ignore file not found");
            return [];
        }

        AnsiConsole.MarkupLine(Msg.Ok("Ignore file found"));
        
        var ignoreFile = await File.ReadAllTextAsync(service.IgnoreFile, _lifetime.CancellationToken);
        return ignoreFile
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(x => new Regex(x))
            .ToList();
    }
}