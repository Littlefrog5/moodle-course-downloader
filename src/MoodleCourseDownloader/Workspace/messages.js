'use strict';

const handlers = {
    firstRun: receiveFirstRun,
    firstRunAccountSaved,
    agentConnections: data => {
        agentClients = data.names;
        renderAgentConnections();
        renderFirstRun();
    },
    logExportFinished: data => {
        $('packLogs').disabled = false;
        $('packLogs').removeAttribute('aria-busy');
        if (data.message) toast(data.message);
    },
    session: onSession,
    comparison: data => toast(data.message),
    courses: onCourses,
    directory: data => {
        state.directoryPending.delete(data.course);
        if (data.sections) {
            state.directories.set(data.course, data);
            state.organizerCached.add(data.course);
        } else if (data.catalogUpdate) {
            state.directories.delete(data.course);
            state.organizerCached.delete(data.course);
        }
        if (state.courseId === data.course) { state.directory = data; renderDirectory(data.catalogUpdate); }
        renderOrganizerEntry(true);
    },
    catalogOverrides: data => { state.overrides = new Map(data.map(value => [value.key, value.category])); },
    categoryReceipt: finishClassification,
    catalogNotice: showCatalogNotice,
    organizerUnavailable: data => {
        if (!state.organizerRequest || state.organizerRequest.id !== data?.requestId) return;
        finishOrganizerRequest();
        renderOrganizerEntry();
        updateCoursesSurface();
        updateCourseActions();
    },
    review: receiveReview,
    deepActivity: data => { if (acceptDeepMessage(data)) $('deepDot').hidden = !data.active; },
    deepList: receiveDeepList,
    deepHistory: receiveDeepHistory,
    deepHistoryChanged: data => {
        if (state.view !== 'deep' || !acceptDeepMessage(data)) return;
        if (data.archived) historyPage = 0;
        if (data.archived && !$('deepHistory').open) $('deepHistory').open = true;
        else loadDeepHistory(historyPage);
    },
    deepDetail: data => {
        if (!acceptDeepMessage(data) || state.view !== 'deep' || deep.taskId !== data.taskId) return;
        deep.detail = data;
        renderDeepDetail();
    },
    deepNotice: receiveDeepNotice,
    deepMarked: data => {
        if (!acceptDeepMessage(data)) return;
        if (data.remove) deep.manualNotes.delete(data.key);
        else deep.manualNotes.set(data.key, data.note);
        if (state.view === 'deep') setDeepNotice(data.message);
        else toast(data.message);
    },
    activityNotices: receiveActivityNotices,
    libraryConfiguration: onLibraryConfiguration,
    weekPreferenceFinished: data => {
        if (state.weekRequest !== data.reviewId) return;
        state.weekRequest = null;
        if (state.review?.id === data.reviewId) renderReviewControls();
    },
    libraryStatus: receiveLibraryStatus,
    scanProgress: data => {
        if (state.review?.id !== data.id || !state.review.scanning) return;
        const stage = data.stage === 'ReadingCourses' ? L('review.scanningCourses') : L('review.scanningFiles');
        setText($('scanMessage'), state.review.scanLine = L('review.scanProgress', stage, data.completed + 1, data.total, data.currentItem));
    },
    pickerAccepted: data => {
        // Waiting for a human in the native dialog has no deadline.
        if (pendingPicker?.requestId === data.requestId) clearTimeout(pendingPicker.timer);
    },
    pickerClosed: finishPicker,
    reviewConfirmed: data => {
        if (state.review?.id !== data.id) return;
        closeReviewMenu();
        finishReviewPreview(true);
        endReviewDrag();
        if (state.view === 'review') rememberDeepCourse('review');
        state.review = null;
        renderOrganizerEntry();
    },
    reviewPreviewFinished: data => {
        if (previewLoading?.requestId === data.requestId) finishReviewPreview(false, true);
    },
    download: data => {
        state.download = data;
        if (data.open) show('downloads');
        renderOrganizerEntry();
        renderDownload();
        updateCoursesSurface();
        updateCourseActions();
    },
    downloadProgress: updateTransferProgress,
    downloadCancelling: () => {
        if ($('cancelDownload')) $('cancelDownload').disabled = true;
        if ($('transferDetail')) setText($('transferDetail'), L('common.cancelling'));
    },
    language: applyLanguage,
    settings: renderSettings,
    toast: data => toast(data.message),
    reset
};
