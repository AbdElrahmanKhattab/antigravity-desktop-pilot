using System.Runtime.InteropServices;
using System.Security;
using DesktopPilot.App.UI;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace DesktopPilot.App.Native;

public sealed class ToastNotifier
{
    private const string AppId = "Antigravity.DesktopPilot";
    private readonly TrayController? _trayFallback;
    private readonly System.Windows.Threading.Dispatcher _dispatcher;
    private bool _aumidSet;

    public event Action<string>? ToastReplyReceived;
    public event Action? ToastClicked;
    public event Action<string>? UpdateToastClicked;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);

    public ToastNotifier(TrayController? trayFallback, System.Windows.Threading.Dispatcher dispatcher)
    {
        _trayFallback = trayFallback;
        _dispatcher = dispatcher;
    }

    public void ShowToast(string title, string body, bool withReplyBox = true)
    {
        var shortBody = body.Length > 180 ? body[..180] + "…" : body;
        try
        {
            if (!_aumidSet)
            {
                SetCurrentProcessExplicitAppUserModelID(AppId);
                _aumidSet = true;
            }

            var escapedTitle = SecurityElement.Escape(title) ?? "Desktop Pilot";
            var escapedBody = SecurityElement.Escape(shortBody) ?? "";

            var actionsXml = withReplyBox
                ? "<actions>" +
                  "<input id=\"reply\" type=\"text\" placeHolderContent=\"Reply to Desktop Pilot...\" />" +
                  "<action content=\"Send\" arguments=\"reply\" activationType=\"foreground\" />" +
                  "</actions>"
                : "";

            var xml =
                $"<toast activationType=\"foreground\" launch=\"open\">" +
                $"<visual><binding template=\"ToastGeneric\">" +
                $"<text>{escapedTitle}</text>" +
                $"<text>{escapedBody}</text>" +
                $"</binding></visual>" +
                $"{actionsXml}" +
                $"</toast>";

            var doc = new XmlDocument();
            doc.LoadXml(xml);

            var toast = new ToastNotification(doc);
            toast.Activated += (_, args) =>
            {
                if (args is ToastActivatedEventArgs targs &&
                    targs.UserInput.TryGetValue("reply", out var rawReply) &&
                    rawReply?.ToString() is string reply &&
                    !string.IsNullOrWhiteSpace(reply))
                {
                    _dispatcher.BeginInvoke(() => ToastReplyReceived?.Invoke(reply.Trim()));
                }
                else
                {
                    _dispatcher.BeginInvoke(() => ToastClicked?.Invoke());
                }
            };

            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
        }
        catch
        {
            _trayFallback?.ShowBalloon(title, shortBody);
        }
    }

    public void ShowUpdateToast(string title, string body, string releaseUrl)
    {
        var shortBody = body.Length > 180 ? body[..180] + "…" : body;
        try
        {
            if (!_aumidSet)
            {
                SetCurrentProcessExplicitAppUserModelID(AppId);
                _aumidSet = true;
            }

            var escapedTitle = SecurityElement.Escape(title) ?? "Desktop Pilot Update";
            var escapedBody = SecurityElement.Escape(shortBody) ?? "";

            var xml =
                $"<toast activationType=\"foreground\" launch=\"open_update\">" +
                $"<visual><binding template=\"ToastGeneric\">" +
                $"<text>{escapedTitle}</text>" +
                $"<text>{escapedBody}</text>" +
                $"</binding></visual>" +
                $"<actions>" +
                $"<action content=\"View Release\" arguments=\"open_update\" activationType=\"foreground\" />" +
                $"</actions>" +
                $"</toast>";

            var doc = new XmlDocument();
            doc.LoadXml(xml);

            var toast = new ToastNotification(doc);
            toast.Activated += (_, _) =>
            {
                _dispatcher.BeginInvoke(() => UpdateToastClicked?.Invoke(releaseUrl));
            };

            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
        }
        catch
        {
            _trayFallback?.ShowBalloon(title, shortBody);
        }
    }
}
