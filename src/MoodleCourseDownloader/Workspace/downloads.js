'use strict';

let downloadAvailabilityKey;
function reportDownloadAvailability(snapshot) {
    if (state.view !== 'review') return;
    const key = JSON.stringify(snapshot);
    if (key === downloadAvailabilityKey) return;
    downloadAvailabilityKey = key;
    try { send('downloadAvailability', snapshot); } catch { /* Logging must not interrupt rendering. */ }
}

function reviewDownloadSelection(review) {
    const libraryEnabled = hasLibraryPaths(review);
    const checkingLibrary = libraryEnabled && (!review.libraryStatus || review.libraryStatus.checking);
    const selected = [];
    let retainedIntent = 0;
    let waitingForSelected = false;
    for (const file of review.files.values()) {
        if (!file.checked) continue;
        if (canCheckFile(file, review, libraryEnabled)) {
            selected.push(file);
        } else {
            ++retainedIntent;
            const status = file.libraryCheckingStatus?.status;
            // An existing row without a decision is never a transfer. Do not omit a checked update
            // or a row that could still require a temporary destination or a fresh local result.
            if (checkingLibrary && (file.updateMode || file.updateToken ||
                (!file.pendingMetadata && (!status || status === 'Unconfigured' || status === 'Missing'))))
                waitingForSelected = true;
        }
    }
    const blockers = [];
    if (!selected.length) blockers.push('NoEligibleSelection');
    if (state.picking) blockers.push('PickingDestination');
    if (pendingCategory) blockers.push('CategorySavePending');
    if (state.weekRequest === review.id) blockers.push('WeekPreferencePending');
    if (working()) blockers.push('DownloadRunning');
    if (review.scanning) blockers.push('Scanning');
    if (review.needsRefresh) blockers.push('ReviewStale');
    if (review.error) blockers.push('ScanFailed');
    if (review.needsLogin || !canUseMoodle()) blockers.push('SignInRequired');
    if (checkingLibrary && (!selected.length || waitingForSelected)) blockers.push('LibraryChecking');
    if (review.zipBusy) blockers.push('ZipBusy');
    return { libraryEnabled, selected, retainedIntent, blockers };
}

function reviewFileCount(count) {
    return count === 1 ? L('review.oneFile') : L('review.fileCount', count);
}

function reviewNeedsDestination(review, libraryEnabled, selected) {
    return review.semester || !libraryEnabled ||
        (!review.libraryStatus.checking && selected.some(file => file.libraryStatus?.status === 'Unconfigured'));
}

function renderReviewControls(visible = filteredFiles(), counts = null) {
    renderOrganizerCourseSwitch();
    const review = state.review;
    if (!review) return;
    const canMove = canReclassify();
    // Avoid rewriting an ancestor selector for every drag handle on an unchanged list.
    if ($('reviewView').dataset.canMove !== String(canMove)) $('reviewView').dataset.canMove = String(canMove);
    const moving = review.picked.size;
    counts ??= reviewCategoryCounts(review);
    const drag = reviewDrag?.active && reviewDrag.review === review ? reviewDrag : null;
    const movingIds = drag ? drag.ids : [...review.picked];
    for (const [categoryKey, { folder, count, spec }] of folderButtons) {
        const total = counts.get(categoryKey);
        folder.disabled = Boolean(state.picking || pendingCategory) || (movingIds.length > 0 && !canMoveIdsToCategory(movingIds, spec));
        folder.dataset.target = String(movingIds.length > 0);
        const filtered = !moving && $('reviewFilter').value === categoryKey;
        folder.dataset.filter = String(filtered);
        const label = moving ? L('drawer.moveFileCount', moving, spec.label) : L(filtered ? 'drawer.clearFilter' : 'drawer.viewFilter', spec.label, total);
        setCopy(folder, 'aria-label', label);
        setCopy(folder, 'title', label);
        setText(count, String(total || 0));
    }
    for (const chip of $('reviewFilterChips').querySelectorAll('.review-filter-chip'))
        chip.setAttribute('aria-pressed', String(chip.dataset.filter === $('reviewFilter').value));
    setText($('reviewViewCount'), visible.length === review.files.size ? reviewFileCount(visible.length) :
        L('review.filteredCount', visible.length, review.files.size));
    const { libraryEnabled, selected, retainedIntent, blockers } = reviewDownloadSelection(review);
    const outside = $('outsideSelection');
    const hiddenCount = visible.length === review.files.size ? 0 : selected.length -
        visible.reduce((count, file) => count + Number(file.checked && canCheckFile(file, review, libraryEnabled)), 0);
    outside.hidden = hiddenCount <= 0;
    if (!outside.hidden) setText($('outsideCount'), L('search.outside', hiddenCount));
    $('reviewTableHeading').dataset.library = String(libraryEnabled);
    paintOrganizeHint();
    $('undoStrip').hidden = !review.undo && !pendingCategory;
    setText($('undoMessage'), pendingCategory ? L('catalog.saving') : review.undo ? L('review.movedCount', review.undo.entries.length, review.undo.category) : '');
    $('undoMove').disabled = !canMove;
    $('selectMoveRows').disabled = !visible.length || !canMove;
    $('clearMoveRows').hidden = !moving;
    $('clearMoveRows').disabled = Boolean(state.picking);
    const batchEligible = visible.filter(canSelectMissing);
    $('toggleDownloadChecks').disabled = !batchEligible.length || state.picking;
    setText($('toggleDownloadChecks'), batchEligible.length && batchEligible.every(file => file.checked)
        ? (libraryEnabled ? L('review.uncheckDownloadable') : L('review.uncheckList'))
        : (libraryEnabled ? L('review.checkDownloadable') : L('review.checkList')));
    const updates = [...review.files.values()].filter(hasRemoteUpdate);
    const different = updates.filter(file => file.libraryStatus.contentCheck === 'Different').length;
    $('libraryUpdateNotice').hidden = !libraryEnabled || !updates.length;
    setText($('libraryUpdateMessage'), different
        ? L('library.contentChangedCount', updates.length, different)
        : L('library.updateCount', updates.length));
    const confirm = $('chooseLocation');
    confirm.disabled = blockers.length !== 0;
    reportDownloadAvailability({ reviewId: review.id, revision: review.revision, total: review.files.size,
        selected: selected.length + retainedIntent, eligible: selected.length, selectable: batchEligible.length, visible: visible.length, blockers });
    if (state.picking) setText(confirm, L('review.choosingLocation'));
    else if (confirm.disabled) setText(confirm, L(review.semester ? 'review.archiveTerm' : 'common.download'));
    else {
        const action = review.semester ? 'review.archiveWithCount' :
            reviewNeedsDestination(review, libraryEnabled, selected) ? 'review.temporaryDownloadWithCount' : 'review.downloadWithCount';
        setText(confirm, L(action, reviewFileCount(selected.length)));
    }
    const canRetry = review.needsRefresh || review.needsDetails || review.error || review.failures?.length || review.needsLogin;
    const message = review.scanning ? review.scanLine || L('review.fetchMissing') :
        !canUseMoodle() ? L('review.refreshOrRelogin') :
            review.needsRefresh ? L('review.coursesRefreshed') :
                review.needsLogin ? L('review.sessionRestored') :
                review.error || (review.needsDetails ? L('review.newItems') : '');
    $('scanNotice').hidden = !message && !canRetry;
    setText($('scanMessage'), message);
    $('scanAction').hidden = !(review.scanning || canRetry || !canUseMoodle());
    setText($('scanAction'), review.scanning ? L('review.pauseScan') : !canUseMoodle() ? L('course.refresh') : review.needsRefresh ? L('review.updateList') : review.needsDetails ? L('review.fetchDetails') : L('review.retryScan'));
    $('scanAction').disabled = state.session.status === 'loading' || Boolean(review.zipBusy);
    renderWeekOptions(review);
}

function renderWeekOptions(review) {
    const courses = reviewCourses(review);
    $('weekOptions').hidden = !courses.length;
    if (!courses.length) return;
    const select = $('weekCourseSelect');
    if (!courses.some(course => course.id === state.weekCourse)) state.weekCourse = courses[0].id;
    $('weekCourseField').hidden = courses.length < 2;
    const choices = courses.map(course => [String(course.id), course.name]);
    if (choices.length !== select.options.length || choices.some(([id, name], index) =>
        id !== select.options[index].value || name !== select.options[index].textContent))
        setOptions(select, choices, String(state.weekCourse));
    select.value = String(state.weekCourse);
    const checkbox = $('downloadWeekPrefix');
    checkbox.checked = Boolean(libraryCourseConfig(state.weekCourse, review)?.prefixDownloadWeek);
    checkbox.disabled = select.disabled = working() || state.picking || Boolean(review.zipBusy) || state.weekRequest === review.id;
    setCopy(checkbox, 'aria-label', L('review.weekCoursePrefix', courseName(state.weekCourse, review)));
    $('weekSessionOnly').hidden = review.libraryPersistent;
}

function setReviewCheck(file, checked) {
    file.checked = checked ? (canSelectMissing(file) || canCheckFile(file)) : false;
    state.review.checks.set(file.key, file.checked);
}

function toggleDownloadChecks() {
    const visible = filteredFiles().filter(canSelectMissing);
    const check = !visible.every(file => file.checked);
    for (const file of visible) {
        setReviewCheck(file, check);
        $(`check-${file.id}`).checked = check;
    }
    renderReviewControls();
}

function requestPicker(action, data) {
    if (pendingPicker || pendingCategory) return;
    const requestId = ++nextWriteRequest;
    const expires = Date.now() + 15000;
    const timer = setTimeout(() => finishPicker({ requestId, message: L('common.operationFailed') }), 15000);
    pendingPicker = { requestId, timer };
    state.picking = true;
    renderReviewControls();
    if (action === 'libraryPickPath') renderLibraryPanel();
    const message = send(action, { requestId, expires, ...data });
    if (message) finishPicker({ requestId, message });
}

function finishPicker({ requestId, message }) {
    if (pendingPicker?.requestId !== requestId) return;
    clearTimeout(pendingPicker.timer);
    pendingPicker = null;
    state.picking = false;
    queueMicrotask(applyPendingReview);
    if (state.review) { renderReviewControls(); renderLibraryPanel(); }
    if (state.view === 'review') $('chooseLocation').focus({ preventScroll: true });
    if (message) toast(message);
}

function transferChoice(file, libraryEnabled) {
    const choice = { id: file.id, category: file.category };
    if (file.manual) choice.manuallyClassified = true;
    if (libraryEnabled && file.updateMode) {
        choice.updateMode = file.updateMode;
        choice.updateToken = file.updateToken;
    }
    return choice;
}

function chooseLocation() {
    const review = state.review;
    if (!review) return;
    endReviewDrag();
    const { selected, libraryEnabled, blockers } = reviewDownloadSelection(review);
    if (blockers.length) return;
    const selection = selected.map(file => transferChoice(file, libraryEnabled));
    const confirmation = { reviewId: review.id, revision: review.revision, selection };
    if (libraryEnabled) confirmation.libraryGeneration = review.libraryStatus.generation;
    requestPicker('chooseLocation', confirmation);
}


function renderDownload() {
    const target = $('downloadCard');
    const download = state.download;
    $('downloadDot').hidden = !working();
    $('downloadBrowse').hidden = Boolean(download);
    target.dataset.state = download?.status || 'empty';
    target.removeAttribute('data-attention');
    if (!download) {
        target.replaceChildren(element('h2', '', L('download.none')));
        return;
    }

    const layout = element('div', 'download-layout');
    const hasFailures = Boolean(download.failures?.length);
    target.toggleAttribute('data-attention', hasFailures || ['error', 'signin', 'incomplete'].includes(download.status));
    const hasDeferredLibraryFiles = Number(download.librarySkippedCount) > 0;
    const status = {
        running: L('download.running'), cancelled: L('download.cancelled'), signin: L('session.expired'),
        incomplete: L('download.unsaved'),
        complete: hasFailures ? L('download.someFailed') : hasDeferredLibraryFiles
            ? download.archiveName ? L('download.archiveDeferred') : L('download.finishedDeferred')
            : download.archiveName ? L('download.archiveDone') : L('download.complete'),
        error: L('download.interrupted')
    };
    const heading = element('h2', '', status[download.status] || L('download.progress'));
    heading.id = 'downloadStatus';
    heading.setAttribute('role', 'status');
    const header = element('div', 'transfer-header');
    header.append(heading);
    layout.append(header, element('p', 'transfer-title', download.title));
    const actions = element('div', 'actions');

    if (working()) {
        const percent = element('strong', 'transfer-percent');
        percent.id = 'transferPercent';
        header.append(percent);
        const progress = element('progress');
        progress.id = 'transferProgress';
        setCopy(progress, 'aria-label', L('download.progress'));
        const detail = element('p', 'muted', L('common.preparing'));
        detail.id = 'transferDetail';
        layout.append(progress, detail);
        actions.append(button(L('download.cancel'), e => {
            e.currentTarget.disabled = true;
            setText(detail, L('common.cancelling'));
            send('cancelDownload');
        }, '', 'cancelDownload'));
    } else {
        const counts = element('div', 'result-counts');
        if (download.savedCount !== undefined) counts.append(element('span', 'pill', L('download.savedCount', download.savedCount)));
        if (download.remainingFiles) counts.append(element('span', 'pill', L('download.remaining', download.remainingFiles)));
        if (Number(download.libraryUpdatedCount) > 0) counts.append(element('span', 'pill', L('download.replacedCount', download.libraryUpdatedCount)));
        if (Number(download.libraryUnchangedCount) > 0) counts.append(element('span', 'pill', L('download.identicalCount', download.libraryUnchangedCount)));
        if (hasDeferredLibraryFiles) counts.append(element('span', 'pill', L('download.deferredCount', download.librarySkippedCount)));
        if (download.archivePending) counts.append(element('span', 'pill', L('download.archivePending')));
        if (download.skippedActivities) counts.append(element('span', 'pill', L('activity.skippedCount', download.skippedActivities)));
        if (counts.childElementCount) layout.append(counts);
        if (download.destination) layout.append(element('p', 'transfer-location', download.destination));
        if (download.archiveName) layout.append(element('p', '', download.archiveName));
        if (download.canRetry) {
            const retry = canUseMoodle() ? button(L('download.retryRemaining'), () => send('retryDownload'), 'primary', 'retryDownload') :
                button(L('course.refresh'), () => send('refresh'), '', 'refreshForDownload');
            retry.disabled = state.session.status === 'loading';
            actions.append(retry);
            layout.append(element('small', 'retry-scope', L('download.retryScope')));
        }
        if (download.savedCount > 0) actions.append(button(L('download.openLocation'), () => send('openDownloadLocation')));
    }
    if (actions.childElementCount) layout.append(actions);
    if (!working()) {
        appendResultDetails(layout, L('download.failures'), download.failures, true);
        appendResultDetails(layout, L('download.scanFailures'), download.scanFailures);
        appendStringDetails(layout, L('download.backups'), download.libraryBackups);
        appendStringDetails(layout, L('download.writtenFolders'), download.libraryDirectories);
        appendResultDetails(layout, L('download.categoryReviews'), download.classificationReviews);
    }
    target.replaceChildren(layout);
    if (working() && download.progress) updateTransferProgress(download.progress);
}

function appendResultDetails(layout, title, entries, highlight = false) {
    if (!entries?.length) return;
    const details = element('details', 'result-details');
    if (highlight) {
        details.classList.add('transfer-failures');
        details.open = entries.length <= 3;
    }
    const list = element('ul');
    for (const entry of entries) list.append(element('li', '', L('common.withDetail', entry.item, entry.reason)));
    details.append(element('summary', '', L('common.detailsCount', title, entries.length)), list);
    layout.append(details);
}

function appendStringDetails(layout, title, entries) {
    const paths = (Array.isArray(entries) ? entries : []).filter(path => typeof path === 'string' && path.trim());
    if (!paths.length) return;
    const details = element('details', 'result-details');
    const list = element('ul');
    for (const path of paths) list.append(element('li', '', path));
    details.append(element('summary', '', L('common.detailsCount', title, paths.length)), list);
    layout.append(details);
}

function updateTransferProgress(info) {
    if (!working() || !$('transferProgress') || $('cancelDownload')?.disabled) return;
    state.download.progress = info;
    const stage = info.stage === 'CreatingArchive' ? L('download.creatingZip') : L('download.transferring');
    const progress = $('transferProgress');
    if (info.total > 0) {
        progress.max = info.total;
        progress.value = Math.min(info.completed, info.total);
        setText($('transferPercent'), `${Math.floor(progress.value * 100 / progress.max)}%`);
    } else {
        progress.removeAttribute('value');
        setText($('transferPercent'), '');
    }
    setText($('transferDetail'), L('download.transferProgress', stage, info.completed, info.total, info.currentItem));
}


$('weekCourseSelect').onchange = e => {
    if (!state.review) return;
    state.weekCourse = reviewCourses().find(course => String(course.id) === e.target.value)?.id ?? null;
    renderWeekOptions(state.review);
};
$('downloadWeekPrefix').onchange = e => {
    const review = state.review;
    if (!review || state.weekCourse == null || state.weekRequest !== null || state.picking || review.zipBusy) return;
    const enabled = e.target.checked;
    state.weekRequest = review.id;
    renderReviewControls();
    if (send('saveWeekPreference', { reviewId: review.id, course: state.weekCourse, enabled }))
        handlers.weekPreferenceFinished({ reviewId: review.id });
};

$('navDownloads').onclick = () => show('downloads');
$('downloadBrowse').onclick = () => show('courses');

$('toggleDownloadChecks').onclick = toggleDownloadChecks;
$('chooseLocation').onclick = chooseLocation;
