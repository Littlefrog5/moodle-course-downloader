using System.Runtime.InteropServices;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed partial class CourseContentPane
{
    private readonly Button _downloadSelection = new();
    private readonly Button _downloadCourse = new();
    private readonly Button _selectAllFiles = new();
    private readonly Button _clearFileSelection = new();
    private bool _batchAvailable;
    private bool _changingSelection;

    internal event Func<BatchDownloadCourse, Task>? BatchDownloadRequested;

    internal IReadOnlyList<MoodleCourseSection>? CachedDirectory(long courseId) =>
        _directoryCache.GetValueOrDefault(courseId);

    internal void SetBatchAvailable(bool available)
    {
        _batchAvailable = available;
        UpdateBatchSelection();
    }

    private void ConfigureBatchSelection(FlowLayoutPanel actions)
    {
        AddAction(actions, _downloadSelection, "下载所选 (0)", async (_, _) => await RequestBatchAsync(selectedOnly: true));
        _downloadSelection.Name = "DownloadSelectedFiles";
        _downloadSelection.MinimumSize = new Size(118, 30);
        AddAction(actions, _downloadCourse, "下载整科", async (_, _) => await RequestBatchAsync(selectedOnly: false));
        _downloadCourse.Name = "DownloadWholeCourse";
        _tooltip.SetToolTip(_downloadCourse, "预览整科的文件和文件夹内容，按确认的分类保存。");
        AddAction(actions, _selectAllFiles, "全选本课", (_, _) => SelectFiles(true));
        AddAction(actions, _clearFileSelection, "清空勾选", (_, _) => SelectFiles(false));
        _directory.BeforeCheck += (_, e) =>
            e.Cancel = !_batchAvailable || e.Node?.Tag is not MoodleCourseItem { CanBatchDownload: true };
        _directory.AfterCheck += (_, _) =>
        {
            if (!_changingSelection)
                UpdateBatchSelection();
        };
    }

    private IEnumerable<TreeNode> FileNodes() => _directory.Nodes.Cast<TreeNode>()
        .SelectMany(section => section.Nodes.Cast<TreeNode>())
        .Where(node => node.Tag is MoodleCourseItem { CanBatchDownload: true });

    private string DirectoryInstructions() => FileNodes().Any()
        ? "勾选文件或文件夹，再打开下载清单。单击名称可打开。"
        : "单击活动名称打开。此课程暂无可直接下载的文件。";

    private void UpdateBatchSelection()
    {
        TreeNode[] files = FileNodes().ToArray();
        int selected = files.Count(node => node.Checked);
        bool show = _item is null && files.Length > 0;
        _downloadSelection.Visible = show;
        _downloadCourse.Visible = show;
        _selectAllFiles.Visible = show;
        _clearFileSelection.Visible = show;
        if (show && _downloadSelection.Parent is { } actions)
        {
            actions.Controls.SetChildIndex(_downloadSelection, 0);
            actions.Controls.SetChildIndex(_downloadCourse, 1);
            actions.Controls.SetChildIndex(_selectAllFiles, 2);
            actions.Controls.SetChildIndex(_clearFileSelection, 3);
        }
        _downloadSelection.Text = $"下载所选 ({selected})";
        _downloadSelection.Enabled = show && _batchAvailable && selected > 0;
        _downloadCourse.Enabled = show && _batchAvailable;
        _selectAllFiles.Enabled = show && _batchAvailable && selected < files.Length;
        _clearFileSelection.Enabled = show && _batchAvailable && selected > 0;
    }

    private void SelectFiles(bool selected)
    {
        if (!_batchAvailable || _item is not null)
            return;

        _directory.BeginUpdate();
        _changingSelection = true;
        try
        {
            foreach (TreeNode node in FileNodes())
                node.Checked = selected;
        }
        finally
        {
            _changingSelection = false;
            _directory.EndUpdate();
            UpdateBatchSelection();
        }
    }

    private async Task RequestBatchAsync(bool selectedOnly)
    {
        if (!_batchAvailable || _item is not null || _courseId is not long id ||
            CachedDirectory(id) is not { } sections || BatchDownloadRequested is not { } request)
            return;

        HashSet<long>? selected = selectedOnly
            ? FileNodes().Where(node => node.Checked).Select(node => ((MoodleCourseItem)node.Tag!).Id).ToHashSet()
            : null;
        if (selected is { Count: 0 })
            return;

        await request(new(id, _courseTitle ?? "课程资料", sections, selected));
    }

    private sealed class CourseDirectoryTree : TreeView
    {
        private const int NoHorizontalScroll = 0x8000; // TVS_NOHSCROLL
        private const uint SetItem = 0x113F; // TVM_SETITEMW
        private const uint State = 0x0008; // TVIF_STATE
        private const uint StateImageMask = 0xF000; // TVIS_STATEIMAGEMASK

        internal CourseDirectoryTree() => CheckBoxes = true;

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                // Long labels have tooltips. Keep the checkboxes reachable when focus moves to a label.
                parameters.Style |= NoHorizontalScroll;
                return parameters;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            HideActivityCheckboxes();
        }

        internal void HideActivityCheckboxes()
        {
            if (!IsHandleCreated)
                return;
            foreach (TreeNode section in Nodes)
            {
                HideCheckbox(section);
                foreach (TreeNode node in section.Nodes)
                    if (node.Tag is not MoodleCourseItem { CanBatchDownload: true })
                        HideCheckbox(node);
            }
        }

        private void HideCheckbox(TreeNode node)
        {
            var item = new TreeViewItem { Mask = State, Handle = node.Handle, StateMask = StateImageMask };
            SendMessage(Handle, SetItem, 0, ref item);
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
        private static extern nint SendMessage(nint handle, uint message, nint wParam, ref TreeViewItem item);

        [StructLayout(LayoutKind.Sequential)]
        private struct TreeViewItem
        {
            internal uint Mask;
            internal nint Handle;
            internal uint State;
            internal uint StateMask;
            internal nint Text;
            internal int TextCapacity;
            internal int Image;
            internal int SelectedImage;
            internal int Children;
            internal nint Data;
        }
    }
}
