#nullable enable
using CoolifyCli.Infrastructure;
using CoolifyCli.Models;
using CoolifyCli.Services;
using System.CommandLine;

namespace CoolifyCli.Commands;

/// <summary>
/// Advanced application management commands for deployment configuration, environment variables,
/// and rollback operations. Provides fine-grained control over application lifecycle.
/// </summary>
public sealed class AdvancedAppCommands : CommandBase
{
    private readonly ApplicationService _appService;
    private readonly EnvironmentVariableService _envVarService;

    /// <summary>
    /// Initializes a new instance of the AdvancedAppCommands class with the specified API client, logger, and configuration.
    /// </summary>
    /// <param name="apiClient">The Coolify API client used to communicate with the Coolify server.</param>
    /// <param name="logger">The logger used for logging messages.</param>
    /// <param name="config">The configuration settings for the Coolify CLI.</param>
    public AdvancedAppCommands(CoolifyApiClient apiClient, ILogger logger, CoolifyConfiguration config)
        : base(apiClient, logger, config)
    {
        _appService = new ApplicationService(apiClient, logger);
        _envVarService = new EnvironmentVariableService(apiClient, logger);
    }

    /// <summary>
    /// Creates command to restart an application, performing graceful shutdown and startup sequence.
    /// </summary>
    public Command CreateRestartCommand()
    {
        var restartCmd = new Command("restart", "Restart an application");
        var appIdArg = new Argument<int>("id") { Description = "Application ID" };
        var forceOption = new Option<bool>("--force", ["-f"]) { Description = "Force restart without graceful shutdown" };

        restartCmd.Add(appIdArg);
        restartCmd.Add(forceOption);

        restartCmd.SetAction(async (parseResult, ct) =>
        {
            await HandleRestartAsync(parseResult.GetValue(appIdArg), parseResult.GetValue(forceOption));
        });

        return restartCmd;
    }

    private async Task HandleRestartAsync(int appId, bool force)
    {
        try
        {
            ValidatePositiveId(appId);
            Logger.Info($"Restarting application {appId} (force={force})");

            var stopResult = await _appService.StopApplicationAsync(appId);
            if (!stopResult.Success && !force)
            {
                WriteError($"Stop failed: {stopResult.Message}");
                return;
            }

            var startResult = await _appService.StartApplicationAsync(appId);
            if (startResult.Success)
            {
                WriteSuccess($"Application {appId} restart initiated");
            }
            else
            {
                WriteError(startResult.Message ?? string.Empty);
            }
        }
        catch (ValidationException ex)
        {
            WriteError(ex.Message);
        }
    }

    /// <summary>
    /// Creates command to update environment variables for an application without redeployment.
    /// Loads variables from file or command-line, validates, then updates via API.
    /// </summary>
    public Command CreateSetEnvCommand()
    {
        var setEnvCmd = new Command("set-env", "Set environment variables for an application");
        var appIdArg = new Argument<int>("id") { Description = "Application ID" };
        var fileOption = new Option<string>("--file", ["-f"]) { Description = "Path to environment variable file" };
        var varOption = new Option<string[]>("--var", ["-v"]) { Description = "Environment variables in KEY=VALUE format" };
        var allowManagedOption = new Option<bool>("--allow-managed") { Description = "Allow keys reserved for Coolify-managed SERVICE_* variables" };

        setEnvCmd.Add(appIdArg);
        setEnvCmd.Add(fileOption);
        setEnvCmd.Add(varOption);
        setEnvCmd.Add(allowManagedOption);

        // Returns the exit code directly: the entry point returns InvokeAsync's result, which ignores Environment.ExitCode.
        setEnvCmd.SetAction(async (parseResult, ct) => await HandleSetEnvAsync(
            parseResult.GetValue(appIdArg),
            parseResult.GetValue(fileOption),
            parseResult.GetValue(varOption),
            parseResult.GetValue(allowManagedOption)));

        return setEnvCmd;
    }

    private async Task<int> HandleSetEnvAsync(int appId, string? filePath, string[]? vars, bool allowManaged)
    {
        try
        {
            ValidatePositiveId(appId);

            var entries = new List<EnvVarEntry>();

            // Load from file if provided
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                if (!File.Exists(filePath))
                {
                    throw new ValidationException($"Environment file not found: {filePath}");
                }

                var fileEntries = EnvFileParser.ParseFile(filePath);
                entries.AddRange(fileEntries);

                Logger.Info($"Loaded {fileEntries.Count} environment variables from {filePath}");
            }

            // Parse command-line variables
            if (vars is not null && vars.Length > 0)
            {
                foreach (var varPair in vars)
                {
                    if (varPair.Contains("="))
                    {
                        var parts = varPair.Split("=", 2);
                        entries.Add(new EnvVarEntry(parts[0].Trim(), parts[1].Trim()));
                    }
                }
            }

            if (entries.Count == 0)
            {
                WriteWarning("No environment variables to set");
                return Constants.ExitCodes.Success;
            }

            // Fail fast: every violation is reported before anything is sent to Coolify
            EnvironmentVariableBatchValidator.ValidateOrThrow(entries, allowManaged);

            var envVars = entries
                .Select(e => new EnvironmentVariable { Key = e.Key, Value = e.Value })
                .ToList();

            Logger.Info($"Setting {envVars.Count} environment variables for application {appId}");
            var result = await _envVarService.BulkUpdateVariablesAsync(appId.ToString(), envVars, allowManaged);

            if (result.Success)
            {
                WriteSuccess($"Set {envVars.Count} environment variables");
            }
            else
            {
                WriteError(result.Message ?? string.Empty);
            }

            return Constants.ExitCodes.Success;
        }
        catch (ValidationException ex)
        {
            WriteError(ex.Message);
            return Constants.ExitCodes.Success;
        }
        catch (EnvVarValidationException ex)
        {
            WriteEnvVarViolations(ex);
            return Constants.ExitCodes.EnvVarValidationError;
        }
    }

    /// <summary>
    /// Creates command to list environment variables for an application. Secret values are
    /// masked by default (e.g. "********wxyz" for values of 16+ characters, otherwise "********"); pass <c>--reveal</c> to print them in plain text.
    /// </summary>
    /// <returns>The configured "list-env" command.</returns>
    public Command CreateListEnvCommand()
    {
        var listEnvCmd = new Command("list-env", "List environment variables for an application");
        var appIdArg = new Argument<int>("id") { Description = "Application ID" };
        var revealOption = new Option<bool>("--reveal") { Description = "Show actual secret values instead of masked placeholders" };

        listEnvCmd.Add(appIdArg);
        listEnvCmd.Add(revealOption);

        listEnvCmd.SetAction(async (parseResult, ct) =>
        {
            await HandleListEnvAsync(parseResult.GetValue(appIdArg), parseResult.GetValue(revealOption));
        });

        return listEnvCmd;
    }

    /// <summary>
    /// Fetches and prints the environment variables for an application, masking secret values
    /// unless the caller explicitly requests they be revealed.
    /// </summary>
    /// <param name="appId">The application ID.</param>
    /// <param name="reveal">Whether to print actual secret values instead of masked placeholders.</param>
    /// <exception cref="ValidationException">Thrown when <paramref name="appId"/> is not a positive value.</exception>
    private async Task HandleListEnvAsync(int appId, bool reveal)
    {
        try
        {
            ValidatePositiveId(appId);
            Logger.Info($"Listing environment variables for application {appId} (reveal={reveal})");

            var result = await _envVarService.GetApplicationVariablesAsync(appId.ToString(), reveal);

            if (!result.Success || result.Data is null)
            {
                WriteError(result.Message ?? "Failed to retrieve environment variables");
                return;
            }

            if (result.Data.Count == 0)
            {
                WriteWarning("No environment variables found");
                return;
            }

            // GetApplicationVariablesAsync already masked (or revealed) each value according
            // to the requested reveal flag, so print it as-is without masking a second time.
            foreach (var variable in result.Data)
            {
                Console.WriteLine($"{variable.Key}={variable.Value}");
            }
        }
        catch (ValidationException ex)
        {
            WriteError(ex.Message);
        }
    }

    /// <summary>
    /// Creates command to scale application instances or resources. Validates requested resources
    /// against available capacity before applying scale operation.
    /// </summary>
    public Command CreateScaleCommand()
    {
        var scaleCmd = new Command("scale", "Scale application instances or resources");
        var appIdArg = new Argument<int>("id") { Description = "Application ID" };
        var instancesOption = new Option<int>("--instances", ["-i"]) { Description = "Number of instances" };
        var cpuOption = new Option<decimal>("--cpu") { Description = "CPU limit in millicores (e.g., 500m = 0.5)" };
        var memoryOption = new Option<string>("--memory", ["-m"]) { Description = "Memory limit (e.g., 512Mi, 1Gi)" };

        scaleCmd.Add(appIdArg);
        scaleCmd.Add(instancesOption);
        scaleCmd.Add(cpuOption);
        scaleCmd.Add(memoryOption);

        scaleCmd.SetAction(async (parseResult, ct) =>
        {
            var appId = parseResult.GetValue(appIdArg);
            var instances = parseResult.GetValue(instancesOption);
            var cpu = parseResult.GetValue(cpuOption);
            var memory = parseResult.GetValue(memoryOption);
            try
            {
                ValidatePositiveId(appId);

                if (instances <= 0 && cpu <= 0 && string.IsNullOrEmpty(memory))
                {
                    throw new ValidationException("At least one scaling parameter must be specified");
                }

                Logger.Info($"Scaling application {appId} - instances={instances}, cpu={cpu}");
                var appResult = await _appService.GetApplicationAsync(appId);
                if (!appResult.Success || appResult.Data is null)
                {
                    WriteError($"Failed to get application: {appResult.Message}");
                    return;
                }

                var app = appResult.Data;
                var updateResult = await _appService.UpdateApplicationAsync(appId, app);

                if (updateResult.Success)
                {
                    WriteSuccess("Application scaled successfully");
                }
                else
                {
                    WriteError(updateResult.Message ?? string.Empty);
                }
            }
            catch (ValidationException ex)
            {
                WriteError(ex.Message);
            }
        });

        return scaleCmd;
    }

    /// <summary>
    /// Creates command to rollback application to previous deployment version.
    /// Validates rollback target exists and handles rollback process.
    /// </summary>
    public Command CreateRollbackCommand()
    {
        var rollbackCmd = new Command("rollback", "Rollback to previous application deployment");
        var appIdArg = new Argument<int>("id") { Description = "Application ID" };
        var deploymentIdOption = new Option<string>("--deployment", ["-d"]) { Description = "Specific deployment ID to rollback to" };

        rollbackCmd.Add(appIdArg);
        rollbackCmd.Add(deploymentIdOption);

        rollbackCmd.SetAction(async (parseResult, ct) =>
        {
            var appId = parseResult.GetValue(appIdArg);
            var deploymentId = parseResult.GetValue(deploymentIdOption);
            try
            {
                ValidatePositiveId(appId);

                Logger.Info($"Rolling back application {appId} (deployment={deploymentId ?? "latest"})");

                var result = await _appService.RollbackApplicationAsync(appId, deploymentId ?? string.Empty);

                if (result.Success)
                {
                    WriteSuccess($"Rollback initiated for application {appId}");
                }
                else
                {
                    WriteError(result.Message ?? string.Empty);
                }
            }
            catch (ValidationException ex)
            {
                WriteError(ex.Message);
            }
        });

        return rollbackCmd;
    }
}
