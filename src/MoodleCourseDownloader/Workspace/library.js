'use strict';

function applyLibraryStatus(data) {
    const review = state.review;
    if (!review || review.semester || data.reviewId !== review.id || data.revision < review.revision) return;
    if (data.revision > review.revision) {
        state.pendingLibraryStatus = data;
        return;
    }
    if (review.libraryStatus && data.generation < review.libraryStatus.generation) return;
    const incoming = new Map((data.files || []).map(file => [file.key, file]));
    const matchingStatus = file => {
        const value = incoming.get(file.key);
        return value && String(value.categoryId) === String(file.category) ? value : null;
    };
    if (data.checking) {
        for (const file of review.files.values()) {
            file.libraryCheckingStatus = matchingStatus(file);
        }
        review.libraryStatus = data;
        renderReview();
        return;
    }
    for (const file of review.files.values()) {
        const next = matchingStatus(file);
        const previous = file.libraryStatus;
        const changed = Boolean(previous) !== Boolean(next) || (previous && next &&
            (previous.status !== next.status || previous.decisionToken !== next.decisionToken ||
                previous.path !== next.path || previous.directory !== next.directory));
        if (changed && file.updateMode) {
            file.updateMode = null;
            file.updateToken = null;
        }
        file.libraryStatus = next;
        file.libraryCheckingStatus = null;
    }
    review.libraryStatus = data;
    renderReview();
}

function receiveLibraryStatus(data) {
    if (state.review?.id !== data.reviewId) return;
    if (reviewDrag?.review.id === data.reviewId || state.picking || pendingCategory) {
        const previous = state.pendingLibraryStatus;
        if (!previous || data.generation >= previous.generation) state.pendingLibraryStatus = data;
        return;
    }
    applyLibraryStatus(data);
}

function applyPendingLibraryStatus() {
    if (reviewDrag || state.picking || pendingCategory || !state.pendingLibraryStatus || !state.review) return;
    const pending = state.pendingLibraryStatus;
    if (pending.reviewId !== state.review.id || pending.revision < state.review.revision) {
        state.pendingLibraryStatus = null;
        return;
    }
    if (pending.revision > state.review.revision) return;
    state.pendingLibraryStatus = null;
    applyLibraryStatus(pending);
}

function requestLibraryRefresh(review, force = false) {
    if (!review || review.zipBusy || !hasLibraryPaths(review)) return;
    const key = `${review.id}:${review.revision}`;
    if (!force && state.libraryRefreshKey === key) return;
    state.libraryRefreshKey = key;
    send('libraryRefresh', { reviewId: review.id, force });
}


const libraryStatusLabels = new Map([
    ['Unconfigured', L('library.unconfigured')], ['Missing', L('library.missing')], ['Current', L('library.current')],
    ['LocalModified', L('library.localModified')], ['ExistingUnknown', L('library.existingUnknown')], ['ExistingElsewhere', L('library.existingElsewhere')],
    ['VersionUnknown', L('library.versionUnknown')], ['UpdateAvailable', L('library.updateAvailable')], ['Conflict', L('library.conflict')],
    ['Unavailable', L('library.unavailable')], ['Ambiguous', L('library.ambiguous')], ['NameVariant', L('library.nameVariant')]
]);
const contentCheckLabels = new Map([
    ['Same', [L('content.same'), L('content.sameDetail')]],
    ['Different', [L('content.different'), L('content.differentDetail')]],
    ['TooLarge', [L('content.tooLarge'), L('content.tooLargeDetail')]],
    ['TimedOut', [L('content.timedOut'), L('content.tryRefresh')]],
    ['Unavailable', [L('content.unavailable'), L('content.tryRefresh')]],
    ['Changed', [L('content.changed'), L('content.tryRefresh')]],
    ['Cancelled', [L('content.cancelled'), L('content.tryRefresh')]]
]);

function canCheckFile(file, review = state.review, libraryEnabled = hasLibraryPaths(review)) {
    if (file.pendingMetadata) return false;
    if (!libraryEnabled) return true;
    if (!review.libraryStatus) return false;
    if (review.libraryStatus.checking) {
        const status = file.libraryCheckingStatus;
        return status?.status === 'Missing' && Boolean(status.directory && status.path) && !file.updateMode && !file.updateToken;
    }
    const status = file.libraryStatus?.status;
    if (status === 'Missing' || status === 'Unconfigured') return true;
    if (file.updateToken && file.updateToken === file.libraryStatus?.decisionToken &&
        ((status === 'UpdateAvailable' && file.updateMode === 'Replace') ||
            (file.libraryStatus?.canKeepBoth && file.updateMode === 'KeepBoth'))) return true;
    return false;
}

// During scanning/status checks, keep selection independent from transfer eligibility.
// A known existing file still requires its own explicit decision; an unresolved row only records intent.
function canSelectMissing(file) {
    if (file.pendingMetadata) return false;
    if (!hasLibraryPaths(state.review)) return true;
    const status = (file.libraryCheckingStatus || file.libraryStatus)?.status;
    return status === 'Missing' || status === 'Unconfigured' || (!status &&
        (state.review.scanning || state.review.libraryStatus?.checking));
}

function makeLibraryStatusCell(file) {
    const cell = element('span', 'library-status-cell');
    const displayStatus = file.libraryCheckingStatus || file.libraryStatus;
    const status = displayStatus?.status;
    cell.dataset.status = status || (state.review.libraryStatus?.checking ? 'Checking' : 'Unknown');
    const content = contentCheckLabels.get(displayStatus?.contentCheck);
    if (content) cell.dataset.contentCheck = displayStatus.contentCheck;
    const snapshotLabel = file.zipPath && (status === 'Current' ? L('zip.memberMatch') : status === 'UpdateAvailable' ? L('zip.memberChanged') : null);
    const label = (file.zipPath && status === 'NameVariant' && displayStatus?.contentCheck === 'Different' ? L('zip.memberDifferent') : content?.[0]) ??
        (snapshotLabel || (status === 'UpdateAvailable' && displayStatus?.possibleUpdate ? L('library.possibleUpdate') : libraryStatusLabels.get(status)));
    cell.append(element('span', 'library-status-label',
        state.review.libraryStatus?.checking ? L('library.checking', label || L('library.readingStatus')) : label || L('library.waitForStatus')));
    const detail = (file.zipPath ? displayStatus?.detail : content?.[1]) || displayStatus?.detail;
    if (detail) cell.append(element('span', 'library-status-detail', detail));
    if (displayStatus?.path) cell.append(fileDisclosure('review.fullPath', displayStatus.path));
    if (file.updateMode) {
        cell.append(element('span', 'library-decision', file.updateMode === 'Replace' ? L('library.chosenReplace') : L('library.chosenCopy')));
    }
    const decisionAllowed = Boolean(file.libraryStatus?.decisionToken) && !file.pendingMetadata && !state.review.libraryStatus?.checking;
    const actions = element('span', 'library-status-actions');
    const chooseDecision = mode => {
        const current = state.review?.files.get(file.id);
        if (!cell.isConnected || !current || current.key !== file.key) return;
        current.updateMode = mode;
        current.updateToken = mode ? current.libraryStatus?.decisionToken : null;
        current.checked = Boolean(mode);
        state.review.checks.set(current.key, current.checked);
        renderReview();
    };
    if (file.libraryStatus?.status === 'UpdateAvailable') {
        actions.append(button(L('library.replace'), () => chooseDecision('Replace'), 'link-button'));
    } else if (file.libraryStatus?.canKeepBoth) {
        actions.append(button(!file.zipPath && file.libraryStatus.status === 'NameVariant' ? L('library.saveMoodleCopy') : L('library.saveCopy'),
            () => chooseDecision('KeepBoth'), 'link-button'));
    }
    for (const action of actions.querySelectorAll('button')) action.disabled = !decisionAllowed;
    // Clearing a pending decision is safe while verifying; making a new decision is not.
    if (file.updateMode) actions.append(button(
        file.libraryStatus?.status === 'UpdateAvailable' ? L('library.skipUpdate') : L('library.skipDecision'), () => chooseDecision(null), 'link-button'));
    if (actions.childElementCount) cell.append(actions);
    return cell;
}


function libraryCourseConfig(courseId, review = state.review) {
    return reviewLibraryCourses(review).find(course => String(course.courseId ?? course.id) === String(courseId)) || null;
}

function invalidateChangedLibraryPaths(review, oldCourses, newCourses) {
    const oldByCourse = new Map((oldCourses || []).map(course => [String(course.courseId ?? course.id), course]));
    const nextByCourse = new Map((newCourses || []).map(course => [String(course.courseId ?? course.id), course]));
    for (const file of review?.files.values() || []) {
        const id = String(file.courseId);
        const oldCourse = oldByCourse.get(id);
        const newCourse = nextByCourse.get(id);
        const pathFor = course => {
            const category = course?.categories?.find(item => String(item.id) === String(file.category));
            return JSON.stringify([course?.rootDirectory || '', category?.directory || '', category?.effectiveDirectory || '']);
        };
        if (pathFor(oldCourse) === pathFor(newCourse)) continue;
        file.updateMode = null;
        file.updateToken = null;
        file.libraryStatus = null;
        file.libraryCheckingStatus = null;
    }
}

function renderLibraryPanel() {
    const review = state.review;
    const courses = reviewCourses(review);
    const available = Boolean(review && !review.semester && (review.courses?.length || review.libraryCourses?.length));
    $('libraryPanel').hidden = !available;
    if (!available) return;

    const courseItems = courses.map(course => [String(course.id), course.name || String(course.id)]);
    const selectedCourse = courses.find(course => String(course.id) === String(state.libraryCourse)) || courses[0];
    state.libraryCourse = selectedCourse?.id ?? null;
    $('libraryCourseField').hidden = courses.length <= 1;
    setOptions($('libraryCourseSelect'), courseItems, String(state.libraryCourse ?? ''));
    $('libraryCourseSelect').disabled = Boolean(review.zipBusy);

    const configuration = libraryCourseConfig(state.libraryCourse, review) || {};
    const configuredCategories = configuration.categories || [];
    const paths = Boolean(configuration.rootDirectory) || configuredCategories.some(category => category.directory || category.effectiveDirectory);
    const summary = $('libraryPanelSummary');
    setText(summary, configuration.rootDirectory
        ? L('library.defaultPath', review.libraryPersistent ? L('library.saved') : L('library.sessionOnly'), configuration.rootDirectory)
        : paths ? L('library.noDefaultWithCategories') : L('library.noDefault'));
    setCopy(summary, 'title', getTextCopy(summary));
    summary.hidden = false;
    $('librarySessionScope').hidden = review.libraryPersistent || Boolean(configuration.rootDirectory);
    $('libraryLocations').replaceChildren();

    const items = [
        { id: null, name: L('library.defaultFolder'), root: true },
        ...[...categories].map(([id, description]) => ({ id, name: id, description, root: false })),
        ...configuredCategories.filter(category => !categories.has(String(category.id))).map(category => ({
            id: category.id, name: category.name || String(category.id), root: false
        }))
    ];
    for (const item of items) {
        const configured = item.root ? null : configuredCategories.find(category => String(category.id) === String(item.id));
        const direct = item.root ? configuration.rootDirectory || '' : configured?.directory || '';
        const effective = item.root ? direct : configured?.effectiveDirectory || '';
        const row = element('div', 'library-location-row');
        const name = element('span', 'library-location-name');
        name.append(element('strong', '', item.name));
        if (item.description) name.append(element('small', '', item.description));
        const path = element('span', 'library-location-path', direct || (item.root ? L('library.noDefault') : effective
            ? L('library.inheritedPath', effective) : L('library.noCustomLocation')));
        const actions = element('span', 'library-location-actions');
        const choose = button(direct ? L('common.change') : L('common.choose'), () => pickLibraryPath(state.libraryCourse, item.id));
        choose.disabled = Boolean(review.zipBusy);
        actions.append(choose);
        const clear = button(L('common.clear'), () => clearLibraryPath(state.libraryCourse, item.id), 'link-button');
        clear.hidden = !direct;
        clear.disabled = Boolean(review.zipBusy);
        actions.append(clear);
        row.append(name, path, actions);
        $('libraryLocations').append(row);
    }
    $('libraryRefresh').disabled = !paths || Boolean(review.libraryStatus?.checking) || Boolean(review.zipBusy);
    $('libraryAddCategory').disabled = !courses.length || state.picking || working() || Boolean(review.zipBusy);
}

function pickLibraryPath(course, category) {
    if (!state.review || state.picking || state.review.zipBusy || course == null) return;
    requestPicker('libraryPickPath', { reviewId: state.review.id, course, category: category ?? null });
}

function clearLibraryPath(course, category) {
    if (!state.review || state.review.zipBusy || course == null) return;
    send('libraryClearPath', { reviewId: state.review.id, course, category: category ?? null });
}

function openLibraryCategoryDialog() {
    const courses = reviewCourses(state.review);
    if (!courses.length || state.review?.zipBusy) return;
    setOptions($('libraryCategoryCourse'), courses.map(course => [String(course.id), course.name || String(course.id)]),
        String(state.libraryCourse ?? courses[0].id));
    $('libraryCategoryCourseField').hidden = courses.length <= 1;
    $('libraryCategoryName').value = '';
    $('libraryCategoryDialog').showModal();
    $('libraryCategoryName').focus();
}

function onLibraryConfiguration(data) {
    const review = state.review;
    if (!review || data.reviewId !== review.id) return;
    if (reviewDrag?.review.id === data.reviewId || state.picking || pendingCategory) {
        state.pendingLibraryConfiguration = data;
        return;
    }
    const courses = data.courses || [];
    invalidateChangedLibraryPaths(review, review.libraryCourses, courses);
    review.libraryCourses = courses;
    review.libraryPersistent = Boolean(data.persistent);
    if (!data.weekOnly) state.libraryRefreshKey = null;
    if (!reviewCourses(review).some(course => String(course.id) === String(state.libraryCourse)))
        state.libraryCourse = reviewCourses(review)[0]?.id ?? null;
    renderReview();
    if (!data.weekOnly) requestLibraryRefresh(review, true);
}

function applyPendingLibraryConfiguration() {
    if (reviewDrag || state.picking || pendingCategory || !state.pendingLibraryConfiguration) return;
    const pending = state.pendingLibraryConfiguration;
    state.pendingLibraryConfiguration = null;
    onLibraryConfiguration(pending);
}


$('libraryCourseSelect').onchange = e => {
    state.libraryCourse = reviewCourses(state.review).find(course => String(course.id) === e.target.value)?.id ?? null;
    renderLibraryPanel();
};
$('libraryRefresh').onclick = () => requestLibraryRefresh(state.review, true);
$('libraryShowUpdates').onclick = () => {
    $('reviewSearch').value = '';
    changeReviewFilter('updates');
};
$('libraryAddCategory').onclick = openLibraryCategoryDialog;
$('cancelLibraryCategory').onclick = () => $('libraryCategoryDialog').close();
$('libraryCategoryForm').addEventListener('submit', event => {
    event.preventDefault();
    const name = $('libraryCategoryName').value.trim();
    if (!name || !state.review || state.review.zipBusy) return;
    const course = reviewCourses(state.review).find(item => String(item.id) === $('libraryCategoryCourse').value)?.id;
    if (course == null) return;
    send('libraryAddCategory', { reviewId: state.review.id, course, name });
    $('libraryCategoryDialog').close();
});
