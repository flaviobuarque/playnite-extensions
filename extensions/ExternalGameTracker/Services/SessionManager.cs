using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ExternalGameTracker.Models;
using ExternalGameTracker.Settings;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace ExternalGameTracker.Services
{
    public class SessionManager : IDisposable
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly IPlayniteAPI _playniteApi;
        private readonly Func<ExternalGameTrackerSettings> _settingsProvider;
        private readonly ConcurrentDictionary<Guid, ActiveSession> _activeSessions = new ConcurrentDictionary<Guid, ActiveSession>();

        public SessionManager(IPlayniteAPI playniteApi, Func<ExternalGameTrackerSettings> settingsProvider)
        {
            _playniteApi = playniteApi;
            _settingsProvider = settingsProvider;
        }

        public bool TryStartSession(Game game, int processId, string executablePath)
        {
            var settings = _settingsProvider();
            if (!settings.EnableTracking)
            {
                logger.Debug("[ExternalGameTracker] Rastreamento desabilitado nas configurações.");
                return false;
            }

            // Prevenção de concorrência: Se o Playnite já está marcando como rodando ou já há sessão ativa
            if (game.IsRunning || _activeSessions.ContainsKey(game.Id))
            {
                logger.Debug($"[ExternalGameTracker] Jogo '{game.Name}' já está marcado como em execução.");
                return false;
            }

            Process processHandle;
            try
            {
                processHandle = Process.GetProcessById(processId);
                if (processHandle.HasExited)
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"[ExternalGameTracker] Não foi possível obter o handle do processo PID {processId}");
                return false;
            }

            var session = new ActiveSession
            {
                GameId = game.Id,
                GameName = game.Name,
                ProcessId = processId,
                ExecutablePath = executablePath,
                StartTime = DateTime.UtcNow,
                ProcessHandle = processHandle
            };

            if (!_activeSessions.TryAdd(game.Id, session))
            {
                processHandle.Dispose();
                return false;
            }

            try
            {
                // Configura detecção passiva de término do processo
                processHandle.EnableRaisingEvents = true;
                processHandle.Exited += (s, e) => EndSession(game.Id);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"[ExternalGameTracker] Falha ao assinar evento Exited para PID {processId}");
                _activeSessions.TryRemove(game.Id, out _);
                processHandle.Dispose();
                return false;
            }

            // Atualiza UI e banco na thread principal do Playnite
            _playniteApi.MainView.UIDispatcher?.Invoke(() =>
            {
                try
                {
                    game.IsRunning = true;
                    game.LastActivity = DateTime.Now;
                    _playniteApi.Database.Games.Update(game);

                    if (settings.ShowNotifications)
                    {
                        _playniteApi.Notifications.Add(new NotificationMessage(
                            $"ext_game_started_{game.Id}",
                            $"[Rastreamento Externo] Detectado: {game.Name} em execução.",
                            NotificationType.Info));
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex, $"[ExternalGameTracker] Erro ao atualizar status de início de '{game.Name}' no Playnite.");
                }
            });

            logger.Info($"[ExternalGameTracker] >>> SESSÃO ATIVADA com sucesso para '{game.Name}' (PID: {processId}) <<<");
            return true;
        }

        public void EndSession(Guid gameId)
        {
            if (!_activeSessions.TryRemove(gameId, out var session))
            {
                return;
            }

            try
            {
                session.ProcessHandle?.Dispose();
            }
            catch
            {
                // Ignora erros ao descartar o handle
            }

            var duration = DateTime.UtcNow - session.StartTime;
            ulong elapsedSeconds = (ulong)duration.TotalSeconds;
            var settings = _settingsProvider();

            _playniteApi.MainView.UIDispatcher?.Invoke(() =>
            {
                try
                {
                    var game = _playniteApi.Database.Games.Get(gameId);
                    if (game != null)
                    {
                        game.IsRunning = false;

                        // Filtro anti-falso positivo (ignora sessões menores que o tempo configurado)
                        if (elapsedSeconds >= (ulong)settings.MinSessionSeconds)
                        {
                            game.Playtime += elapsedSeconds;
                            logger.Info($"[ExternalGameTracker] Sessão encerrada: '{game.Name}'. Tempo adicionado: {elapsedSeconds}s (Total: {game.Playtime}s)");
                        }
                        else
                        {
                            logger.Info($"[ExternalGameTracker] Sessão de '{game.Name}' descartada por ser menor que {settings.MinSessionSeconds}s ({elapsedSeconds}s).");
                        }

                        _playniteApi.Database.Games.Update(game);

                        if (settings.ShowNotifications && elapsedSeconds >= (ulong)settings.MinSessionSeconds)
                        {
                            var ts = TimeSpan.FromSeconds(elapsedSeconds);
                            string timeFormatted = ts.TotalHours >= 1 
                                ? $"{(int)ts.TotalHours}h {ts.Minutes}m" 
                                : $"{ts.Minutes}m {ts.Seconds}s";

                            _playniteApi.Notifications.Add(new NotificationMessage(
                                $"ext_game_stopped_{game.Id}",
                                $"[Rastreamento Externo] Sessão de {game.Name} encerrada ({timeFormatted}).",
                                NotificationType.Info));
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex, $"[ExternalGameTracker] Erro ao encerrar sessão de jogo ({gameId}) no Playnite.");
                }
            });
        }

        public List<ActiveSession> GetActiveSessions()
        {
            return _activeSessions.Values.ToList();
        }

        public void StopGame(Game game, LibraryIndexer indexer)
        {
            if (game == null)
            {
                return;
            }

            var confirm = _playniteApi.Dialogs.ShowMessage(
                $"Deseja encerrar o jogo '{game.Name}'?",
                "Encerrar jogo",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            Task.Run(() => StopGameProcessesAsync(game, indexer));
        }

        private void StopGameProcessesAsync(Game game, LibraryIndexer indexer)
        {
            bool hasTrackedSession = _activeSessions.TryGetValue(game.Id, out var session);
            var targetPids = CollectGameProcessIds(game, indexer, session);

            bool hadProcesses = targetPids.Count > 0;
            bool terminatedAny = false;
            bool accessDenied = false;

            foreach (int pid in targetPids)
            {
                var outcome = TryTerminateProcess(pid);
                if (outcome == StopOutcome.Terminated)
                {
                    terminatedAny = true;
                }
                else if (outcome == StopOutcome.AccessDenied)
                {
                    accessDenied = true;
                }
            }

            if (hasTrackedSession)
            {
                if (terminatedAny)
                {
                    EndSession(game.Id);
                    return;
                }

                if (accessDenied)
                {
                    PromptClearTracking(
                        game,
                        $"Não foi possível encerrar o processo de '{game.Name}' (protegido por anti-cheat ou executando como Administrador).\n\nDeseja encerrar apenas o rastreamento no Playnite?",
                        isTrackedSession: true);
                }
                return;
            }

            if (!hadProcesses || accessDenied)
            {
                string reason = accessDenied
                    ? $"Não foi possível encerrar o processo de '{game.Name}' (protegido por anti-cheat ou executando como Administrador)."
                    : $"Nenhum processo ativo correspondente a '{game.Name}' foi encontrado.";

                PromptClearTracking(
                    game,
                    $"{reason}\n\nDeseja marcar o jogo como parado no Playnite?",
                    isTrackedSession: false);
            }
        }

        private static HashSet<int> CollectGameProcessIds(Game game, LibraryIndexer indexer, ActiveSession session)
        {
            var pids = new HashSet<int>();
            if (session != null && session.ProcessId > 0)
            {
                pids.Add(session.ProcessId);
            }

            if (indexer == null)
            {
                return pids;
            }

            int currentPid = Process.GetCurrentProcess().Id;
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == currentPid || pids.Contains(proc.Id))
                    {
                        continue;
                    }

                    string exePath = ProcessHelper.GetProcessExecutablePath(proc.Id, maxRetries: 1, retryDelayMs: 0);
                    if (string.IsNullOrEmpty(exePath))
                    {
                        continue;
                    }

                    string fileName = Path.GetFileName(exePath);
                    if (fileName.StartsWith("Playnite", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (indexer.IsExecutableMatchForGame(game, exePath))
                    {
                        pids.Add(proc.Id);
                    }
                }
                catch
                {
                    // Ignora processos inacessíveis durante varredura
                }
                finally
                {
                    proc.Dispose();
                }
            }

            return pids;
        }

        private static StopOutcome TryTerminateProcess(int pid)
        {
            try
            {
                using (var proc = Process.GetProcessById(pid))
                {
                    if (proc.HasExited)
                    {
                        return StopOutcome.Terminated;
                    }

                    // Tenta fechamento gracioso antes de forçar o encerramento
                    if (proc.CloseMainWindow())
                    {
                        proc.WaitForExit(1500);
                    }

                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        proc.WaitForExit(1000);
                    }

                    return StopOutcome.Terminated;
                }
            }
            catch (ArgumentException)
            {
                return StopOutcome.Terminated;
            }
            catch (InvalidOperationException)
            {
                return StopOutcome.Terminated;
            }
            catch (Win32Exception ex)
            {
                logger.Warn(ex, $"[ExternalGameTracker] Acesso negado ao encerrar PID {pid}.");
                return StopOutcome.AccessDenied;
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"[ExternalGameTracker] Falha inesperada ao encerrar PID {pid}.");
                return StopOutcome.Failed;
            }
        }

        private void PromptClearTracking(Game game, string message, bool isTrackedSession)
        {
            _playniteApi.MainView.UIDispatcher?.Invoke(() =>
            {
                var choice = _playniteApi.Dialogs.ShowMessage(
                    message,
                    "Encerrar jogo",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (choice != MessageBoxResult.Yes)
                {
                    return;
                }

                if (isTrackedSession)
                {
                    EndSession(game.Id);
                }
                else
                {
                    var dbGame = _playniteApi.Database.Games.Get(game.Id);
                    if (dbGame != null && dbGame.IsRunning)
                    {
                        dbGame.IsRunning = false;
                        _playniteApi.Database.Games.Update(dbGame);
                    }
                }
            });
        }

        private enum StopOutcome
        {
            Terminated,
            AccessDenied,
            Failed
        }

        public void StopAll()
        {
            foreach (var kvp in _activeSessions)
            {
                try
                {
                    kvp.Value.ProcessHandle?.Dispose();
                    var game = _playniteApi.Database.Games.Get(kvp.Key);
                    if (game != null && game.IsRunning)
                    {
                        var duration = DateTime.UtcNow - kvp.Value.StartTime;
                        ulong elapsedSeconds = (ulong)duration.TotalSeconds;
                        game.IsRunning = false;
                        if (elapsedSeconds >= (ulong)_settingsProvider().MinSessionSeconds)
                        {
                            game.Playtime += elapsedSeconds;
                        }
                        _playniteApi.Database.Games.Update(game);
                    }
                }
                catch
                {
                    // Limpeza preventiva
                }
            }
            _activeSessions.Clear();
        }

        public void Dispose()
        {
            StopAll();
        }
    }
}
