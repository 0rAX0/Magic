using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Playnite.SDK;

namespace Magic
{
    public static class GameScanner
    {
        private const long MediumCandidateSizeBytes = 50L * 1024 * 1024;
        private const long LargeCandidateSizeBytes = 150L * 1024 * 1024;
        private const int MinimumAcceptedScore = 30;

        private static readonly ILogger logger = LogManager.GetLogger();
        // Installers, uninstallers, redistributables and crash tools: never used as the play action.
        private static readonly Regex[] BlockedExecutablePatterns =
        {
            new Regex(@"uninstall", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"^unins\d{3}$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"setup(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"redist", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"prereq", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"^(?:oalinst|dotnetfx|ndp\d|xnafx|physx)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"unitycrashhandler", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"(?:^|[^a-z0-9])(crash|report)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"crash(?:report|reporter|handler|send|pad)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"report(?:crash|error|tool|client)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        };

        // Used only when a game has nothing else, because some games start through them.
        private static readonly Regex[] LastResortExecutablePatterns =
        {
            new Regex(@"launcher", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"updater", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        };

        private static readonly string[] BlockedDirectoryNames =
        {
            "commonredist",
            "redist",
            "redistributables",
            "installer",
            "prerequisites",
            "prereqs"
        };

        private static readonly string[] PreferredPathKeywords =
        {
            "binaries",
            "win64",
            "x64"
        };

        private static readonly string[] TechnicalDirectoryNames =
        {
            "game",
            "games",
            "binaries",
            "binary",
            "bin",
            "win64",
            "win32",
            "x64",
            "x86",
            "windowsnoeditor",
            "shipping",
            "release",
            "build",
            "engine",
            "app",
            "apps",
            "package",
            "packages",
            "test",
            "tests",
            "demo",
            "sample",
            "steam",
            "gog",
            "epic"
        };

        private static readonly Regex[] GameNameCleanupPatterns =
        {
            new Regex(@"\s*[\(\[\-_\s]*(goty(?:\s+edition)?)[\)\]]*\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\s*[\(\[\-_\s]*(deluxe\s+edition)[\)\]]*\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new Regex(@"\s*[\(\[\-_\s]*(ultimate\s+edition)[\)\]]*\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            // Store tags only when bracketed or set off by " - ", so names like "Full Steam" stay whole.
            new Regex(@"(?:\s*[\(\[]\s*(?:steam|pc)\s*[\)\]]|\s+-\s+(?:steam|pc))\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)
        };

        public static GameScanResult ScanGames(IEnumerable<string> gamesFolders, CancellationToken cancelToken)
        {
            var result = new GameScanResult();
            var detectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var gamesFolder in GetConfiguredRoots(gamesFolders))
            {
                if (cancelToken.IsCancellationRequested)
                {
                    logger.Info("Magic game scan canceled before completion.");
                    break;
                }

                if (!Directory.Exists(gamesFolder))
                {
                    logger.Warn($"Magic skipped unavailable root: {gamesFolder}");
                    continue;
                }

                logger.Info($"Magic scanning root: {gamesFolder}");

                IEnumerable<string> gameDirectories;
                try
                {
                    gameDirectories = Directory.EnumerateDirectories(gamesFolder)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch (Exception exception)
                {
                    logger.Error(exception, $"Magic failed to enumerate game folders in root {gamesFolder}");
                    continue;
                }

                // Added only after listing succeeds, so an unreadable root does not look empty.
                result.AvailableRoots.Add(gamesFolder);

                foreach (var gameDirectory in gameDirectories)
                {
                    if (cancelToken.IsCancellationRequested)
                    {
                        logger.Info("Magic game scan canceled while scanning folders.");
                        break;
                    }

                    logger.Info($"Magic checking game folder: {gameDirectory}");

                    string stableDirectory;
                    string logicalGameDirectory;
                    string cleanedGameName;
                    ExecutableMatch executableMatch;
                    try
                    {
                        stableDirectory = PathUtilities.Normalize(gameDirectory);
                        logicalGameDirectory = ResolveLogicalGameDirectory(stableDirectory);
                        if (!string.Equals(logicalGameDirectory, stableDirectory, StringComparison.OrdinalIgnoreCase))
                        {
                            logger.Info($"Magic resolved wrapper folder '{stableDirectory}' to logical game folder '{logicalGameDirectory}'.");
                        }

                        var gameNameCandidates = ResolveGameNameCandidates(stableDirectory, logicalGameDirectory);
                        var folderName = gameNameCandidates[0];
                        cleanedGameName = CleanGameName(folderName);

                        executableMatch = FindBestExecutable(
                            logicalGameDirectory,
                            folderName,
                            cleanedGameName,
                            gameNameCandidates.Skip(1));
                    }
                    catch (Exception exception)
                    {
                        logger.Error(exception, $"Magic failed to inspect game folder {gameDirectory}");
                        result.UncheckedDirectories.Add(gameDirectory);
                        continue;
                    }

                    if (executableMatch == null || string.IsNullOrWhiteSpace(executableMatch.ExecutablePath))
                    {
                        logger.Info($"Magic skipped folder because no executable was found: {gameDirectory}");
                        continue;
                    }

                    var detectedGame = new DetectedGame(
                        cleanedGameName,
                        logicalGameDirectory,
                        executableMatch.ExecutablePath,
                        stableDirectory.ToLowerInvariant());

                    if (detectedIds.Add(detectedGame.StableId))
                    {
                        result.DetectedGames.Add(detectedGame);
                        logger.Info($"Magic detected game '{detectedGame.GameName}' with executable '{detectedGame.ExecutablePath}' using selection '{executableMatch.MatchReason}' (score {executableMatch.Score}).");
                    }
                    else
                    {
                        logger.Warn($"Magic ignored duplicate detected game path: {detectedGame.GameDirectory}");
                    }
                }
            }

            return result;
        }

        private static ExecutableMatch FindBestExecutable(
            string gameDirectory,
            string folderName,
            string cleanedGameName,
            IEnumerable<string> alternateFolderNames)
        {
            var candidates = CollectExecutableCandidates(gameDirectory, folderName);
            if (candidates.Count == 0)
            {
                return null;
            }

            var preferredCandidates = candidates
                .Where(candidate => !candidate.HasBadKeyword)
                .ToList();

            var scoringCandidates = preferredCandidates.Count > 0
                ? preferredCandidates
                : candidates;

            if (preferredCandidates.Count > 0 && preferredCandidates.Count != candidates.Count)
            {
                logger.Info($"Magic excluded {candidates.Count - preferredCandidates.Count} launcher or updater candidate(s) in folder: {gameDirectory}");
            }

            var scoredCandidates = scoringCandidates
                .Select(candidate => ScoreCandidate(candidate, folderName, cleanedGameName, alternateFolderNames))
                .OrderByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.Candidate.FileSizeBytes)
                .ThenBy(candidate => candidate.Candidate.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var scoredCandidate in scoredCandidates)
            {
                logger.Info($"Magic candidate '{scoredCandidate.Candidate.FilePath}' scored {scoredCandidate.Score}: {scoredCandidate.ScoreSummary}");
            }

            var bestCandidate = scoredCandidates[0];

            if (bestCandidate.Score < MinimumAcceptedScore)
            {
                var fallbackCandidate = scoredCandidates
                    .OrderByDescending(candidate => candidate.Candidate.FileSizeBytes)
                    .ThenBy(candidate => candidate.Candidate.FilePath, StringComparer.OrdinalIgnoreCase)
                    .First();

                logger.Info($"Magic fell back to the largest executable because the best score was below {MinimumAcceptedScore}: {fallbackCandidate.Candidate.FilePath}");
                return new ExecutableMatch(
                    fallbackCandidate.Candidate.FilePath,
                    $"largest executable fallback because best score {bestCandidate.Score} was below {MinimumAcceptedScore}",
                    fallbackCandidate.Score);
            }

            return new ExecutableMatch(
                bestCandidate.Candidate.FilePath,
                bestCandidate.ScoreSummary,
                bestCandidate.Score);
        }

        private static List<ExecutableCandidate> CollectExecutableCandidates(string gameDirectory, string folderName)
        {
            var executablePaths = Directory.EnumerateFiles(gameDirectory, "*.exe", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (executablePaths.Count == 0)
            {
                return new List<ExecutableCandidate>();
            }

            var candidates = new List<ExecutableCandidate>();

            foreach (var executablePath in executablePaths)
            {
                FileInfo fileInfo;
                try
                {
                    fileInfo = new FileInfo(executablePath);
                }
                catch (Exception exception)
                {
                    logger.Warn($"Magic failed to inspect executable candidate '{executablePath}': {exception.Message}");
                    continue;
                }

                var normalizedPath = PathUtilities.Normalize(executablePath);
                var executableName = Path.GetFileNameWithoutExtension(executablePath) ?? string.Empty;
                var normalizedName = NormalizeName(executableName);

                // An executable named exactly like its game is the game, even if that name is "Crash".
                var matchesFolderName = string.Equals(normalizedName, NormalizeName(folderName), StringComparison.OrdinalIgnoreCase);

                if (IsInBlockedDirectory(gameDirectory, normalizedPath) ||
                    (!matchesFolderName && MatchesAny(BlockedExecutablePatterns, executableName)))
                {
                    logger.Info($"Magic ignored installer or utility executable: {normalizedPath}");
                    continue;
                }

                candidates.Add(new ExecutableCandidate(
                    normalizedPath,
                    executableName,
                    normalizedName,
                    fileInfo.Length,
                    !matchesFolderName && MatchesAny(LastResortExecutablePatterns, executableName)));
            }

            return candidates;
        }

        private static ScoredExecutableCandidate ScoreCandidate(
            ExecutableCandidate candidate,
            string folderName,
            string cleanedGameName,
            IEnumerable<string> alternateFolderNames)
        {
            var score = 0;
            var reasons = new List<string>();
            var normalizedFolderName = NormalizeName(folderName);
            var normalizedGameName = NormalizeName(cleanedGameName);
            var normalizedAlternateNames = (alternateFolderNames ?? Enumerable.Empty<string>())
                .Select(NormalizeName)
                .Where(name =>
                    !string.IsNullOrWhiteSpace(name) &&
                    !string.Equals(name, normalizedFolderName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, normalizedGameName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!string.IsNullOrWhiteSpace(normalizedFolderName))
            {
                if (string.Equals(candidate.NormalizedFileName, normalizedFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    score += 80;
                    reasons.Add("exact folder-name match (+80)");
                }
                else if (candidate.NormalizedFileName.Contains(normalizedFolderName))
                {
                    score += 60;
                    reasons.Add("folder-name contains match (+60)");
                }
            }

            if (normalizedAlternateNames.Any(name =>
                    string.Equals(candidate.NormalizedFileName, name, StringComparison.OrdinalIgnoreCase)))
            {
                score += 50;
                reasons.Add("parent-folder exact match (+50)");
            }
            else if (normalizedAlternateNames.Any(name => candidate.NormalizedFileName.Contains(name)))
            {
                score += 30;
                reasons.Add("parent-folder contains match (+30)");
            }

            if (!string.IsNullOrWhiteSpace(normalizedGameName) &&
                !string.Equals(normalizedGameName, normalizedFolderName, StringComparison.OrdinalIgnoreCase) &&
                candidate.NormalizedFileName.Contains(normalizedGameName))
            {
                score += 40;
                reasons.Add("cleaned game-name contains match (+40)");
            }

            if (HasSameInitial(candidate.NormalizedFileName, normalizedFolderName, normalizedGameName, normalizedAlternateNames))
            {
                score += 35;
                reasons.Add("same first-letter match (+35)");
            }

            if (PreferredPathKeywords.Any(keyword => candidate.FilePath.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                score += 50;
                reasons.Add("preferred binaries path (+50)");
            }

            if (candidate.FileSizeBytes >= LargeCandidateSizeBytes)
            {
                score += 60;
                reasons.Add("file size >= 150 MB (+60)");
            }
            else if (candidate.FileSizeBytes >= MediumCandidateSizeBytes)
            {
                score += 40;
                reasons.Add("file size >= 50 MB (+40)");
            }

            if (candidate.HasBadKeyword)
            {
                score -= 200;
                reasons.Add("bad keyword penalty (-200)");
            }

            if (reasons.Count == 0)
            {
                reasons.Add("no strong signals");
            }

            return new ScoredExecutableCandidate(candidate, score, string.Join(", ", reasons));
        }

        private static bool MatchesAny(Regex[] patterns, string executableName)
        {
            return patterns.Any(pattern => pattern.IsMatch(executableName));
        }

        // Only folders inside the game are checked, never the path leading to it.
        private static bool IsInBlockedDirectory(string gameDirectory, string executablePath)
        {
            var relativeDirectory = (Path.GetDirectoryName(executablePath) ?? string.Empty)
                .Substring(gameDirectory.Length);

            return relativeDirectory
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeName)
                .Any(name => BlockedDirectoryNames.Contains(name));
        }

        private static string CleanGameName(string folderName)
        {
            var cleanedName = folderName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(cleanedName))
            {
                return string.Empty;
            }

            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var pattern in GameNameCleanupPatterns)
                {
                    var updatedName = pattern.Replace(cleanedName, string.Empty).Trim();
                    if (!string.Equals(updatedName, cleanedName, StringComparison.Ordinal))
                    {
                        cleanedName = updatedName;
                        changed = true;
                    }
                }
            }

            cleanedName = cleanedName
                .Trim()
                .TrimEnd('-', '_', ' ', '(', '[', '{');

            return string.IsNullOrWhiteSpace(cleanedName)
                ? folderName?.Trim() ?? string.Empty
                : cleanedName;
        }

        private static string NormalizeName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            return new string(value
                .Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());
        }

        private static string ResolveLogicalGameDirectory(string initialGameDirectory)
        {
            var currentDirectory = PathUtilities.Normalize(initialGameDirectory);

            while (true)
            {
                if (Directory.EnumerateFiles(currentDirectory, "*.exe", SearchOption.TopDirectoryOnly).Any())
                {
                    return currentDirectory;
                }

                var childDirectories = Directory.EnumerateDirectories(currentDirectory)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (childDirectories.Count != 1)
                {
                    return currentDirectory;
                }

                var onlyChildDirectory = PathUtilities.Normalize(childDirectories[0]);
                var onlyChildName = Path.GetFileName(onlyChildDirectory) ?? string.Empty;
                if (IsTechnicalDirectoryName(onlyChildName))
                {
                    return currentDirectory;
                }

                currentDirectory = onlyChildDirectory;
            }
        }

        private static List<string> ResolveGameNameCandidates(string stableDirectory, string logicalGameDirectory)
        {
            var candidateNames = new List<string>();
            var currentDirectory = PathUtilities.Normalize(logicalGameDirectory);
            var normalizedStableDirectory = PathUtilities.Normalize(stableDirectory);

            while (true)
            {
                var candidateName = Path.GetFileName(currentDirectory) ?? string.Empty;
                if (!IsTechnicalDirectoryName(candidateName) && !string.IsNullOrWhiteSpace(candidateName))
                {
                    candidateNames.Add(candidateName);
                }

                if (string.Equals(currentDirectory, normalizedStableDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var parentDirectory = Directory.GetParent(currentDirectory)?.FullName;
                if (string.IsNullOrWhiteSpace(parentDirectory))
                {
                    break;
                }

                currentDirectory = PathUtilities.Normalize(parentDirectory);
            }

            if (candidateNames.Count > 0)
            {
                return candidateNames
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return new List<string>
            {
                Path.GetFileName(logicalGameDirectory) ?? Path.GetFileName(stableDirectory) ?? string.Empty
            };
        }

        private static bool HasSameInitial(
            string executableName,
            string normalizedFolderName,
            string normalizedGameName,
            IReadOnlyCollection<string> normalizedAlternateNames)
        {
            if (string.IsNullOrWhiteSpace(executableName))
            {
                return false;
            }

            var executableInitial = executableName[0];
            if (!string.IsNullOrWhiteSpace(normalizedFolderName) && normalizedFolderName[0] == executableInitial)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(normalizedGameName) && normalizedGameName[0] == executableInitial)
            {
                return true;
            }

            return normalizedAlternateNames.Any(name => name[0] == executableInitial);
        }

        private static bool IsTechnicalDirectoryName(string directoryName)
        {
            var normalizedName = NormalizeName(directoryName);
            if (string.IsNullOrWhiteSpace(normalizedName))
            {
                return false;
            }

            return TechnicalDirectoryNames.Any(technicalName =>
                string.Equals(normalizedName, technicalName, StringComparison.OrdinalIgnoreCase));
        }

        private static IEnumerable<string> GetConfiguredRoots(IEnumerable<string> gamesFolders)
        {
            return (gamesFolders ?? Enumerable.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(PathUtilities.Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public sealed class DetectedGame
    {
        public DetectedGame(string gameName, string gameDirectory, string executablePath, string stableId)
        {
            GameName = gameName;
            GameDirectory = gameDirectory;
            ExecutablePath = executablePath;
            StableId = stableId;
        }

        public string GameName { get; }

        public string GameDirectory { get; }

        public string ExecutablePath { get; }

        public string StableId { get; }
    }

    public sealed class GameScanResult
    {
        public List<string> AvailableRoots { get; } = new List<string>();

        // Game folders that could not be read. Their games must not be treated as removed.
        public List<string> UncheckedDirectories { get; } = new List<string>();

        public List<DetectedGame> DetectedGames { get; } = new List<DetectedGame>();
    }

    public sealed class ExecutableMatch
    {
        public ExecutableMatch(string executablePath, string matchReason, int score)
        {
            ExecutablePath = executablePath;
            MatchReason = matchReason;
            Score = score;
        }

        public string ExecutablePath { get; }

        public string MatchReason { get; }

        public int Score { get; }
    }

    internal sealed class ExecutableCandidate
    {
        public ExecutableCandidate(string filePath, string fileName, string normalizedFileName, long fileSizeBytes, bool hasBadKeyword)
        {
            FilePath = filePath;
            FileName = fileName;
            NormalizedFileName = normalizedFileName;
            FileSizeBytes = fileSizeBytes;
            HasBadKeyword = hasBadKeyword;
        }

        public string FilePath { get; }

        public string FileName { get; }

        public string NormalizedFileName { get; }

        public long FileSizeBytes { get; }

        public bool HasBadKeyword { get; }
    }

    internal sealed class ScoredExecutableCandidate
    {
        public ScoredExecutableCandidate(ExecutableCandidate candidate, int score, string scoreSummary)
        {
            Candidate = candidate;
            Score = score;
            ScoreSummary = scoreSummary;
        }

        public ExecutableCandidate Candidate { get; }

        public int Score { get; }

        public string ScoreSummary { get; }
    }
}
