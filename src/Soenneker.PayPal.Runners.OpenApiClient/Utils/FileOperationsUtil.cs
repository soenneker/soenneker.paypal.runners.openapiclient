using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.OpenApi;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.OpenApi.Merger.Abstract;
using Soenneker.PayPal.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System.Collections.Generic;
using System.Text.Json;
using Soenneker.Utils.Yaml.Abstract;

namespace Soenneker.PayPal.Runners.OpenApiClient.Utils;

///<inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IOpenApiMerger _openApiMerger;
    private readonly IOpenApiFixer _openApiFixer;
    private readonly IYamlUtil _yamlUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil, IFileUtil fileUtil,
        IDirectoryUtil directoryUtil, IOpenApiMerger openApiMerger, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer, IYamlUtil yamlUtil)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _openApiMerger = openApiMerger;
        _openApiFixer = openApiFixer;
        _yamlUtil = yamlUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}",
            cancellationToken: cancellationToken);

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

        string openApiSourceUrl = _configuration["PayPal:ClientGenerationUrl"] ?? "https://github.com/paypal/paypal-rest-api-specifications/tree/main/openapi";

        (string openApiGitUrl, string? repositorySubdirectory) = ResolveGitRepositorySource(openApiSourceUrl);

        string sourceDirectory = await _gitUtil.CloneToTempDirectory(openApiGitUrl, cancellationToken: cancellationToken);
        string specsDirectory = Path.GetFullPath(Path.Combine(sourceDirectory, repositorySubdirectory ?? ""));
        string relativeDirectory = Path.GetRelativePath(sourceDirectory, specsDirectory);
        if (Path.IsPathRooted(relativeDirectory) || relativeDirectory == ".." ||
            relativeDirectory.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The repository subdirectory must remain inside the cloned repository.");
        for (DirectoryInfo? directory = new(specsDirectory); directory != null && directory.FullName != Path.TrimEndingDirectorySeparator(sourceDirectory); directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The repository subdirectory must not traverse symbolic links or junctions.");

        string[] sourceFiles = Directory.EnumerateFiles(specsDirectory, "*", new EnumerationOptions
            { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(static file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (string sourceFile in sourceFiles)
        {
            if (!sourceFile.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                await _yamlUtil.SaveAsJson(sourceFile, sourceFile, true, cancellationToken);
        }

        foreach (string sourceFile in sourceFiles)
        {
            if (await IsOpenApiDocument(sourceFile, cancellationToken))
                await _openApiFixer.Fix(sourceFile, sourceFile, cancellationToken).NoSync();
        }

        OpenApiDocument merged = await _openApiMerger.MergeDirectory(specsDirectory, cancellationToken);

        string json = _openApiMerger.ToJson(merged);

        await _fileUtil.Write(targetFilePath, json, true, cancellationToken);

        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");

        await _openApiFixer.Fix(targetFilePath, fixedFilePath, cancellationToken);

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "PayPalOpenApiClient", Constants.Library, gitDirectory, cancellationToken)
                        .NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, srcDirectory, cancellationToken)
            .NoSync();
    }

    private static (string gitUrl, string? repositorySubdirectory) ResolveGitRepositorySource(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> path = uri.AbsolutePath;
            Span<Range> segments = stackalloc Range[5];
            int count = path.Split(segments, '/', StringSplitOptions.RemoveEmptyEntries);
            if (count >= 2)
            {
                string gitUrl = $"https://github.com/{path[segments[0]]}/{path[segments[1]]}";
                if (count == 5 && path[segments[2]].Equals("tree", StringComparison.OrdinalIgnoreCase))
                {
                    ReadOnlySpan<char> directory = path[segments[4]].TrimEnd('/');
                    if (directory.Contains("//", StringComparison.Ordinal))
                        return (gitUrl, string.Join(Path.DirectorySeparatorChar, directory.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries)));

                    return (gitUrl, string.Create(directory.Length, directory, static (dest, value) =>
                        value.Replace(dest, '/', Path.DirectorySeparatorChar)));
                }

                return (gitUrl, null);
            }
        }

        return (source, null);
    }

    /// <summary>
    /// Deletes all except csproj.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                        _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask<bool> IsOpenApiDocument(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = _fileUtil.OpenRead(path, log: false);
        int first = stream.ReadByte();
        stream.Position = 0;
        // Retain StreamReader's UTF-16 and UTF-32 BOM support for non-UTF-8 specifications.
        using JsonDocument document = first is 0xff or 0xfe or 0
            ? JsonDocument.Parse(await _fileUtil.Read(path, log: false, cancellationToken))
            : await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        JsonElement root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object && (root.TryGetProperty("openapi"u8, out _) || root.TryGetProperty("swagger"u8, out _));
    }

    private async ValueTask BuildAndPush(string gitDirectory, string srcDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(srcDirectory, Constants.Library + ".csproj");

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
        {
            _logger.LogError("Build was not successful, exiting...");
            return;
        }

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");

        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
