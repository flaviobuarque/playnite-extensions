using System.Windows.Input;

namespace ExternalGameTracker.Models
{
    /// <summary>
    /// Exposes commands from ExternalGameTracker to Playnite Desktop themes via PluginSettings.
    /// </summary>
    public class ThemeActionsContext
    {
        public ICommand StopGameCommand { get; }

        public ThemeActionsContext(ICommand stopGameCommand)
        {
            StopGameCommand = stopGameCommand;
        }
    }
}
