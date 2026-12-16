using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Webion.IIS.Cli.Branches.Services.Deploy;

/// <summary>
/// A zipped deploy bundle stored in a temporary directory.
/// The bundle is fully built on disk before any remote operation,
/// so its size is known before the remote service is stopped.
/// Disposing the bundle deletes the temporary directory.
/// </summary>
public sealed class DeployBundle : IDisposable
{
    private readonly DirectoryInfo _workDir;
    private readonly ILogger _logger;

    private DeployBundle(DirectoryInfo workDir, string zipPath, ILogger logger)
    {
        _workDir = workDir;
        _logger = logger;
        ZipPath = zipPath;
        Length = new FileInfo(zipPath).Length;
    }

    public string ZipPath { get; }
    public long Length { get; }

    public static DeployBundle Create(string bundleDir, IReadOnlyList<Regex> ignores, ILogger logger)
    {
        var workDir = Directory.CreateTempSubdirectory("wid_deploy_");
        logger.LogDebug("Created temporary directory {TmpDir}", workDir.FullName);

        try
        {
            var stagingDir = Path.Combine(workDir.FullName, "staging");
            var zipPath = Path.Combine(workDir.FullName, "bundle.zip");

            CopyBundleFiles(bundleDir, stagingDir, ignores, logger);

            var sourceDir = Path.Combine(stagingDir, bundleDir);
            if (!Directory.Exists(sourceDir))
                Directory.CreateDirectory(sourceDir);

            ZipFile.CreateFromDirectory(sourceDir, zipPath);
            logger.LogDebug("Created bundle {ZipPath}", zipPath);

            return new DeployBundle(workDir, zipPath, logger);
        }
        catch
        {
            TryDelete(workDir, logger);
            throw;
        }
    }

    private static void CopyBundleFiles(string bundleDir, string stagingDir, IReadOnlyList<Regex> ignores, ILogger logger)
    {
        logger.LogDebug("Ignoring files: {Ignores}", string.Join(", ", ignores));

        var files = Directory.EnumerateFiles(bundleDir, "*.*", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            logger.LogTrace("Handling file {File}", file);

            var isIgnored = ignores.Any(x => x.IsMatch(file));
            if (isIgnored)
            {
                logger.LogTrace("File {File} ignored", file);
                continue;
            }

            var tmpFilePath = Path.Combine(stagingDir, file);
            var tmpFileDir = Path.GetDirectoryName(tmpFilePath);
            if (tmpFileDir is not null)
                Directory.CreateDirectory(tmpFileDir);

            File.Copy(file, tmpFilePath);
            logger.LogTrace("Copied file {File} to {TmpFilePath}", file, tmpFilePath);
        }
    }

    public void Dispose()
    {
        TryDelete(_workDir, _logger);
    }

    private static void TryDelete(DirectoryInfo dir, ILogger logger)
    {
        try
        {
            dir.Refresh();
            if (dir.Exists)
                dir.Delete(recursive: true);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not delete temporary directory {TmpDir}", dir.FullName);
        }
    }
}
