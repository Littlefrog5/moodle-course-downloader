using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed class WorkspacePreviewDialog : Form
{
    private readonly CourseFilePreview? _preview;
    private readonly Label _notice = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true };

    internal WorkspacePreviewDialog(string title, MoodleCourseFileResult file, Font font,
        UiMessage? organizerSource = null, string language = UiStrings.Chinese)
    {
        string T(string key) => UiStrings.Render(UiMessage.L(key), language);
        Icon = Branding.WindowIcon;
        Text = DisplayText.DisplayItem(file.FileName ?? title);
        if (organizerSource is not null)
            Text = $"{UiStrings.Render(organizerSource, language)} · {Text}";
        Font = font;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        ClientSize = new Size(920, 680);
        MinimumSize = new Size(540, 360);
        BackColor = Color.FromArgb(248, 249, 246);

        var content = new Panel { Dock = DockStyle.Fill };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 50, Padding = new Padding(12, 8, 12, 0) };
        var back = new Button { AutoSize = true, Text = organizerSource is null ? T("preview.backToDirectory") : T("preview.backToOrganizer"), DialogResult = DialogResult.Cancel };
        actions.Controls.Add(back);
        if (organizerSource is null)
            actions.Controls.Add(new Button { AutoSize = true, Text = T("preview.organizeAndDownload"), DialogResult = DialogResult.OK });
        CancelButton = back;

        _notice.Text = file.PreviewTooLarge ? T("preview.sizeLimit") :
            T("preview.unsupportedBuiltIn");
        content.Controls.Add(_notice);
        Controls.Add(content);
        Controls.Add(actions);

        if (file.PreviewBytes is { } bytes && file.PreviewExtension is { } extension)
        {
            _notice.Text = T("preview.opening");
            _preview = new CourseFilePreview(language) { Dock = DockStyle.Fill, Visible = false };
            content.Controls.Add(_preview);
            _preview.ViewerFailed += (_, _) => ShowPreviewFailure();
            Shown += async (_, _) => await LoadPreviewAsync(bytes, extension);
        }
    }

    private async Task LoadPreviewAsync(byte[] bytes, string extension)
    {
        try
        {
            // A visible child window is needed for WebView2 controller creation.
            _preview!.Visible = true;
            _preview.BringToFront();
            await _preview.ShowFileAsync(bytes, extension, CancellationToken.None);
            if (!IsDisposed && !Disposing && _preview.Visible)
                _notice.Visible = false;
        }
        catch (Exception)
        {
            ShowPreviewFailure();
        }
    }

    private void ShowPreviewFailure()
    {
        if (IsDisposed || Disposing || !Visible || _preview is null)
            return;
        _notice.Text = _preview.FailureMessage;
        _notice.Visible = true;
        _preview.Hide();
    }
}
