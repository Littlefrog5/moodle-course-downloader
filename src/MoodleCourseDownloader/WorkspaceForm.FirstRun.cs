using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly FirstRunStore? _firstRunStore;
    private FirstRunProgress? _firstRun;
    private bool _firstRunVisible;

    private bool CanUseFirstRun(FirstRunStep step) => _courseViewVisible && _firstRunVisible && _firstRun?.Step == step;

    private void PublishFirstRun(bool focus = false, bool openHome = false) => Send("firstRun", new
    {
        visible = _firstRunVisible,
        step = (_firstRun?.Step ?? FirstRunStep.Account).ToString().ToLowerInvariant(),
        agentAvailable = _agentSetup.Available, focus, openHome
    });

    private Task HandleFirstRunAsync(string action, JsonElement data)
    {
        if (action == "firstRunOpen" && _settingsViewVisible)
        {
            if (!_firstRunVisible && _firstRun is not { End: FirstRunEnd.Pending })
                _firstRun = new(FirstRunStep.Account, _firstRun?.End ?? FirstRunEnd.Skipped);
            _firstRunVisible = true;
            PublishFirstRun(focus: true, openHome: true);
        }
        else if (_courseViewVisible && _firstRunVisible && _firstRun is { } progress)
        {
            switch (action)
            {
                case "firstRunCollapse":
                    _firstRunVisible = false;
                    PublishFirstRun(focus: true);
                    break;
                case "firstRunSkip":
                case "firstRunFinish" when progress.Step == FirstRunStep.Location:
                    _firstRunVisible = false;
                    SaveFirstRun(progress with { End = action == "firstRunFinish" ? FirstRunEnd.Completed : FirstRunEnd.Skipped });
                    PublishFirstRun(focus: true);
                    break;
                case "firstRunNext" when progress.Step != FirstRunStep.Location:
                case "firstRunBack" when progress.Step != FirstRunStep.Account:
                    SaveFirstRun(progress with { Step = progress.Step + (action == "firstRunNext" ? 1 : -1) });
                    PublishFirstRun(focus: true);
                    break;
                case "firstRunSaveAccount" when progress.Step == FirstRunStep.Account:
                    return ChangeAccountAsync("firstRunSaveAccount", data);
                case "firstRunRetryLogin" when progress.Step == FirstRunStep.Account:
                    return RefreshCoursesAsync();
                case "firstRunLocations":
                    long course = Number(data, "course");
                    if (progress.Step == FirstRunStep.Location && _sessionReady && !_refreshing && _courses.ContainsKey(course) &&
                        _review?.ScanCancellation is null)
                        return OpenReviewAsync("course", course, data, locationsOnly: true);
                    RejectReviewRequest(Number(data, "organizerRequestId"), L("firstRun.locationUnavailable"));
                    break;
            }
        }
        else if (action == "firstRunLocations") RejectReviewRequest(Number(data, "organizerRequestId"));
        return Task.CompletedTask;
    }

    private void SaveFirstRun(FirstRunProgress value)
    {
        _firstRun = value;
        if (_firstRunStore?.Save(value) == false)
            Send("toast", new { message = L("firstRun.progressSaveFailed") });
    }

}
