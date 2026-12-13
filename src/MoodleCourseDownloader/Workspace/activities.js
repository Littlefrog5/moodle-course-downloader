'use strict';

function visibleActivityNotices(review = state.review) {
    return (review?.activityNotices || []).filter(notice => !notice.dismissed);
}

function renderActivityNotices(review) {
    const host = $('activityNotices');
    const notices = review?.activityNotices || [];
    host.replaceChildren();
    const active = visibleActivityNotices(review);
    const hasDismissed = notices.some(notice => notice.dismissed);
    host.hidden = !active.length && !hasDismissed;
    if (host.hidden) return;

    for (const notice of active) {
        const items = Array.isArray(notice.items) ? notice.items : [];
        const row = element('div', 'activity-notice');
        row.dataset.courseId = String(notice.courseId ?? notice.course ?? '');
        const text = element('div', 'activity-notice-content');
        if (review.semester || notices.length > 1)
            text.append(element('strong', 'activity-notice-course', notice.course || courseName(notice.courseId, review)));
        const view = button(L('activity.showCount', items.length), () => openActivityDialog(review, notice), 'link-button activity-view-link');
        view.dataset.courseId = String(notice.courseId ?? notice.course ?? '');
        text.append(view);
        const close = button('×', event => dismissActivityNotice(review, notice, event.currentTarget), 'activity-notice-close');
        setCopy(close, 'aria-label', L('activity.dismissCourse', notice.course || courseName(notice.courseId, review)));
        close.dataset.courseId = String(notice.courseId ?? notice.course ?? '');
        row.append(text, close);
        host.append(row);
    }
    const total = notices.reduce((sum, notice) => sum + (notice.items?.length || 0), 0);
    if (hasDismissed)
        host.append(button(L('activity.showCount', total), () => openActivityDialog(review), 'link-button activity-manual-view', 'activityManualView'));
}

function dismissActivityNotice(review, notice, closeButton) {
    const courseId = notice.courseId ?? notice.course;
    const signature = notice.signature ?? '';
    closeButton.disabled = true;
    send('dismissActivityNotice', {
        reviewId: review.id, revision: review.revision, courseId, signature
    });
}

function openActivityDialog(review, onlyNotice = null) {
    const notices = onlyNotice ? [onlyNotice] : (review.activityNotices || []);
    const list = $('activityDialogList');
    list.replaceChildren();
    let count = 0;
    for (const notice of notices) {
        const items = Array.isArray(notice.items) ? notice.items : [];
        if (!items.length) continue;
        const courseId = notice.courseId ?? notice.course;
        list.append(element('h3', 'activity-dialog-course', notice.course || courseName(courseId, review)));
        for (const item of items) {
            ++count;
            const module = [item.module, item.section].filter(Boolean).join(' · ');
            const label = element('span');
            label.append(element('strong', '', item.name || (item.id ? String(item.id) : L('item.moodleActivity'))));
            if (module) label.append(element('small', '', module));
            const open = button('', () => {
                send('openActivity', { course: courseId, activity: item.id });
                $('activityDialog').close();
            }, 'activity-dialog-item');
            open.dataset.courseId = String(courseId ?? '');
            open.dataset.activityId = String(item.id ?? '');
            open.append(label, element('span', 'muted', L('activity.open')));
            list.append(open);
        }
    }
    $('activityDialogHelp').hidden = count !== 0;
    setText($('activityDialogHelp'), count ? '' : L('activity.noTitles'));
    if (!$('activityDialog').open) $('activityDialog').showModal();
}

function closeActivityDialog() {
    if ($('activityDialog')?.open) $('activityDialog').close();
}

function sendZipExpansion(file, mode) {
    const review = state.review;
    if (!review || review.zipBusy) return;
    const data = { reviewId: review.id, revision: review.revision, fileId: file?.id ?? 0, mode };
    if (file?.key != null) data.key = file.key;
    send('expandZip', data);
}

function renderZipControls(review) {
    const archives = [...(review?.files.values() || [])].filter(file =>
        ['Available', 'Expanded', 'Unavailable'].includes(file.zipState));
    const available = archives.filter(file => file.zipState === 'Available');
    $('expandAllZips').hidden = !available.length;
    $('expandAllZips').disabled = Boolean(review?.zipBusy);
    setText($('expandAllZips'), L('zip.expandAll'));
    $('cancelZipExpansion').hidden = !review?.zipBusy;
    $('cancelZipExpansion').disabled = !review;
    const message = review?.zipNotice || (review?.zipBusy ? L('zip.reading') : '');
    setText($('zipNotice'), message);
    $('zipNotice').hidden = !message;
}

function makeZipActions(file) {
    if (file.zipOriginalOnly || !['Available', 'Expanded', 'Unavailable'].includes(file.zipState)) return null;
    const review = state.review;
    const actions = element('span', 'zip-row-actions');
    actions.dataset.zipFileId = String(file.id);
    actions.dataset.zipKey = String(file.key || '');
    const add = (label, mode) => {
        const action = button(label, () => sendZipExpansion(file, mode), 'link-button');
        action.dataset.zipAction = mode;
        action.dataset.zipFileId = String(file.id);
        action.dataset.zipKey = String(file.key || '');
        actions.append(action);
    };
    if (file.zipState === 'Available') add(L('zip.expand'), 'auto');
    if (file.zipState === 'Unavailable') add(L('zip.retry'), 'auto');
    if (file.zipState !== 'Expanded') add(L('zip.chooseLocal'), 'local');
    else add(L('zip.chooseLocalAgain'), 'local');
    add(L('zip.readMoodleAgain'), 'remote');
    for (const action of actions.querySelectorAll('button')) action.disabled = Boolean(review?.zipBusy);
    return actions;
}


$('expandAllZips').onclick = () => sendZipExpansion(null, 'auto');
$('cancelZipExpansion').onclick = () => {
    if (state.review?.zipBusy) send('cancelZipExpansion', { reviewId: state.review.id });
};
$('closeActivityDialog').onclick = closeActivityDialog;
