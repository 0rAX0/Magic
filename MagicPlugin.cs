using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace Magic
{
    [LoadPlugin]
    public class MagicPlugin : LibraryPlugin
    {
        private const string PluginName = "Magic";
        private const string HiddenGamesFileName = "hidden-games.txt";
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly MagicSettings settings;

        public override Guid Id { get; } = Guid.Parse("6be4d8fa-b4cc-4a6c-97ea-6850c09dc5b4");
        public override string Name => PluginName;
        public override string LibraryIcon => Path.Combine(
            Path.GetDirectoryName(typeof(MagicPlugin).Assembly.Location) ?? string.Empty,
            "icon.png");

        public MagicPlugin(IPlayniteAPI api) : base(api)
        {
            settings = new MagicSettings(this);
            Properties = new LibraryPluginProperties
            {
                HasSettings = true
            };
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return settings;
        }

        public override UserControl GetSettingsView(bool firstRunSettings)
        {
            return new MagicSettingsView();
        }

        public override IEnumerable<GameMetadata> GetGames(LibraryGetGamesArgs args)
        {
            try
            {
                var configuredRoots = settings.GetGamesFolders();
                if (configuredRoots.Count == 0)
                {
                    logger.Info("Magic library scan skipped because no games folders are configured.");
                    return Enumerable.Empty<GameMetadata>();
                }

                logger.Info($"Magic library scan started with {configuredRoots.Count} configured root(s).");
                var scanResult = GameScanner.ScanGames(configuredRoots, args.CancelToken);
                if (scanResult.AvailableRoots.Count == 0)
                {
                    logger.Warn("Magic library scan skipped because none of the configured roots are currently available.");
                    return Enumerable.Empty<GameMetadata>();
                }

                var detectedGames = scanResult.DetectedGames;
                var detectedIds = new HashSet<string>(
                    detectedGames.Select(game => game.StableId),
                    StringComparer.OrdinalIgnoreCase);

                var newOrOwnGames = ExcludeGamesAlreadyInLibrary(detectedGames);
                var metadata = newOrOwnGames
                    .Select(CreateInstalledMetadata)
                    .ToList();

                var existingGames = PlayniteApi.Database.Games
                    .Where(game => game.PluginId == Id && !string.IsNullOrWhiteSpace(game.GameId))
                    .ToList();
                var hiddenByMagic = LoadHiddenGameIds();

                UpdateFoundGames(existingGames, detectedGames, hiddenByMagic);

                // A canceled scan has not seen every folder, so it cannot tell what is missing.
                if (args.CancelToken.IsCancellationRequested)
                {
                    SaveHiddenGameIds(hiddenByMagic);
                    logger.Info($"Magic library scan canceled. Detected games: {detectedGames.Count}, nothing marked missing.");
                    return metadata;
                }

                var markedMissingCount = 0;

                foreach (var existingGame in existingGames)
                {
                    if (!detectedIds.Contains(existingGame.GameId) &&
                        IsUnderAnyRoot(existingGame.InstallDirectory, scanResult.AvailableRoots) &&
                        !IsUnderAnyRoot(existingGame.InstallDirectory, scanResult.UncheckedDirectories))
                    {
                        metadata.Add(CreateMissingMetadata(existingGame));
                        markedMissingCount++;
                        HideMissingGame(existingGame, hiddenByMagic);
                        logger.Info($"Magic marked game as uninstalled because it was not found during scan: {existingGame.Name} ({existingGame.InstallDirectory})");
                    }
                }

                SaveHiddenGameIds(hiddenByMagic);
                logger.Info($"Magic library scan completed. Available roots: {scanResult.AvailableRoots.Count}, detected games: {detectedGames.Count}, marked missing: {markedMissingCount}.");
                return metadata;
            }
            catch (Exception exception)
            {
                logger.Error(exception, "Magic library scan failed.");
                return Enumerable.Empty<GameMetadata>();
            }
        }

        // Leaves out folders that a game added by hand or by another library already points into.
        private List<DetectedGame> ExcludeGamesAlreadyInLibrary(IEnumerable<DetectedGame> detectedGames)
        {
            var otherGamePaths = PlayniteApi.Database.Games
                .Where(game => game.PluginId != Id)
                .SelectMany(GetGamePaths)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var remainingGames = new List<DetectedGame>();
            foreach (var detectedGame in detectedGames)
            {
                // The stable ID is the game's top folder directly under a configured root.
                if (otherGamePaths.Any(path => PathUtilities.IsSameOrUnder(path, detectedGame.StableId)))
                {
                    logger.Info($"Magic skipped game that is already in the library: {detectedGame.GameDirectory}");
                    continue;
                }

                remainingGames.Add(detectedGame);
            }

            return remainingGames;
        }

        // The install folder and executable paths of a library entry, as absolute paths.
        private IEnumerable<string> GetGamePaths(Game game)
        {
            var installDirectory = ExpandPath(game, game.InstallDirectory);
            if (PathUtilities.IsAbsolute(installDirectory))
            {
                yield return installDirectory;
            }

            foreach (var action in game.GameActions ?? Enumerable.Empty<GameAction>())
            {
                if (action.Type != GameActionType.File)
                {
                    continue;
                }

                var actionPath = ExpandPath(game, action.Path);
                if (PathUtilities.IsAbsolute(actionPath))
                {
                    yield return actionPath;
                    continue;
                }

                // A bare file name is relative to the action's working folder.
                var workingDirectory = ExpandPath(game, action.WorkingDir);
                if (!string.IsNullOrWhiteSpace(actionPath) && PathUtilities.IsAbsolute(workingDirectory))
                {
                    yield return workingDirectory;
                }
            }
        }

        // Resolves Playnite variables such as {InstallDir} and removes surrounding quotes.
        private string ExpandPath(Game game, string path)
        {
            return string.IsNullOrWhiteSpace(path)
                ? string.Empty
                : PlayniteApi.ExpandGameVariables(game, path).Trim().Trim('"');
        }

        private GameMetadata CreateInstalledMetadata(DetectedGame detectedGame)
        {
            var executableDirectory = Path.GetDirectoryName(detectedGame.ExecutablePath) ?? detectedGame.GameDirectory;

            return new GameMetadata
            {
                Name = detectedGame.GameName,
                GameId = detectedGame.StableId,
                InstallDirectory = detectedGame.GameDirectory,
                IsInstalled = true,
                Source = new MetadataNameProperty(PluginName),
                Icon = new MetadataFile(detectedGame.ExecutablePath),
                GameActions = new List<GameAction>
                {
                    new GameAction
                    {
                        Type = GameActionType.File,
                        Path = detectedGame.ExecutablePath,
                        WorkingDir = executableDirectory,
                        IsPlayAction = true,
                        TrackingMode = TrackingMode.Directory,
                        TrackingPath = detectedGame.GameDirectory
                    }
                }
            };
        }

        // Playnite ignores play actions and visibility for games it already has, so both are updated here.
        private void UpdateFoundGames(
            IEnumerable<Game> existingGames,
            IEnumerable<DetectedGame> detectedGames,
            ISet<string> hiddenByMagic)
        {
            var detectedById = detectedGames.ToDictionary(game => game.StableId, StringComparer.OrdinalIgnoreCase);

            foreach (var existingGame in existingGames)
            {
                if (!detectedById.TryGetValue(existingGame.GameId, out var detectedGame))
                {
                    continue;
                }

                var changed = RepairPlayActions(existingGame, detectedGame);

                // Only games that Magic hid are shown again; games hidden by the user stay hidden.
                if (hiddenByMagic.Remove(existingGame.GameId) && existingGame.Hidden)
                {
                    existingGame.Hidden = false;
                    changed = true;
                }

                if (changed)
                {
                    PlayniteApi.Database.Games.Update(existingGame);
                }
            }
        }

        // Replaces a play action only when its file inside the game folder no longer exists.
        private static bool RepairPlayActions(Game existingGame, DetectedGame detectedGame)
        {
            var changed = false;
            var brokenActions = (existingGame.GameActions ?? Enumerable.Empty<GameAction>())
                .Where(action =>
                    action.IsPlayAction &&
                    action.Type == GameActionType.File &&
                    PathUtilities.IsAbsolute(action.Path) &&
                    PathUtilities.IsSameOrUnder(action.Path, existingGame.GameId) &&
                    !File.Exists(action.Path));

            foreach (var action in brokenActions)
            {
                logger.Info($"Magic replaced missing executable '{action.Path}' with '{detectedGame.ExecutablePath}'.");
                action.Path = detectedGame.ExecutablePath;
                action.WorkingDir = Path.GetDirectoryName(detectedGame.ExecutablePath) ?? detectedGame.GameDirectory;
                action.TrackingPath = detectedGame.GameDirectory;
                changed = true;
            }

            return changed;
        }

        // Each missing game is hidden once, so a user who shows it again is not overruled.
        private void HideMissingGame(Game existingGame, ISet<string> hiddenByMagic)
        {
            if (existingGame.Hidden || !hiddenByMagic.Add(existingGame.GameId))
            {
                return;
            }

            existingGame.Hidden = true;
            PlayniteApi.Database.Games.Update(existingGame);
        }

        private HashSet<string> LoadHiddenGameIds()
        {
            var path = Path.Combine(GetPluginUserDataPath(), HiddenGamesFileName);
            var ids = File.Exists(path) ? File.ReadAllLines(path) : new string[0];
            return new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        }

        private void SaveHiddenGameIds(IEnumerable<string> ids)
        {
            var directory = GetPluginUserDataPath();
            Directory.CreateDirectory(directory);
            File.WriteAllLines(Path.Combine(directory, HiddenGamesFileName), ids);
        }

        private static bool IsUnderAnyRoot(string path, IEnumerable<string> roots)
        {
            return roots.Any(root => PathUtilities.IsSameOrUnder(path, root));
        }

        private GameMetadata CreateMissingMetadata(Game existingGame)
        {
            return new GameMetadata
            {
                Name = existingGame.Name,
                GameId = existingGame.GameId,
                IsInstalled = false,
                Source = new MetadataNameProperty(PluginName),
                GameActions = new List<GameAction>()
            };
        }
    }
}
