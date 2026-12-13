'use strict';

setOptions($('reviewFilter'), [['all', L('category.allMaterials')], ['pending', L('category.reviewNeeded')], ...[...categories].map(([value, label]) => [value, label])], 'all');

function receiveReview(data) {
    const request = state.organizerRequest;
    const reply = Boolean(data.organizerRequestId);
    if (reply && request?.id !== data.organizerRequestId) return;
    if (reply && request.locationSetup && (data.courses?.length !== 1 || data.courses[0].id !== request.course)) return;
    if (!reply && data.open && request) return;
    if (!data.open && state.review?.id !== data.id) return;
    if (state.review && data.id < state.review.id) return;
    if (state.review?.id === data.id && data.revision < state.review.revision) return;
    if (!reply && state.review?.id === data.id && (reviewDrag?.review.id === data.id || state.picking || pendingCategory)) {
        const pending = state.pendingReview;
        if (!pending || data.revision > pending.revision) state.pendingReview = pending && data.files == null
            ? { ...pending, ...data, files: pending.files } : data;
        else if (data.revision === pending.revision) state.pendingReview = { ...pending, ...data, files: data.files ?? pending.files };
        return;
    }
    if (state.pendingReview?.id === data.id && state.pendingReview.revision <= data.revision) state.pendingReview = null;
    const same = state.review?.id === data.id;
    const previous = same ? state.review : null;
    const sameRevision = same && previous.revision === data.revision;
    const checks = new Map(previous?.checks || []);
    const knownKeys = previous?.knownKeys || new Set();
    if (previous) for (const file of previous.files.values())
        if (!file.pendingMetadata && !checks.has(file.key)) checks.set(file.key, file.checked);
    if (!same) {
        clearCategoryDropFeedback();
        setCategoryDrawerOpen(false);
        $('reviewFilter').value = 'all';
        $('reviewSearch').value = '';
        $('scanFailures').open = false;
        state.libraryCourse = null;
        state.weekCourse = null;
        state.weekRequest = null;
        $('reviewScroll').scrollTop = 0;
        $('reviewList').scrollTop = 0;
        state.libraryRefreshKey = null;
    }
    const oldByKey = new Map([...(previous?.files.values() || [])].map(file => [file.key, file]));
    const files = data.files == null && sameRevision ? previous.files : new Map((data.files || []).map(file => {
        const old = oldByKey.get(file.key);
        const hasOverride = state.overrides.has(file.key);
        const override = hasOverride ? state.overrides.get(file.key) : old?.manual ? old.category : null;
        const category = override || file.category;
        const categoryChanged = old && (String(old.category) !== String(category) || String(old.courseId) !== String(file.courseId));
        const oldStatus = old?.libraryStatus;
        const libraryStatus = !categoryChanged ? oldStatus : null;
        const statusChanged = categoryChanged || !oldStatus || !libraryStatus;
        const oldDecision = !statusChanged ? old?.updateMode : null;
        const archiveExpanded = file.zipState === 'Expanded' &&
            (old ? old.zipState !== 'Expanded' : !checks.has(file.key));
        const newArchiveMember = Boolean(file.zipPath && !old && previous);
        const checked = archiveExpanded ? false : checks.has(file.key) ? checks.get(file.key) :
            newArchiveMember ? true : (!data.keepNewUnchecked || !same || knownKeys.has(file.key));
        if (archiveExpanded) checks.set(file.key, false);
        else if (newArchiveMember && !checks.has(file.key)) checks.set(file.key, checked);
        return [file.id, {
            ...file, baseCategory: file.category, category, manual: Boolean(override), libraryStatus,
            checked: !file.pendingMetadata && checked,
            updateMode: oldDecision || null,
            updateToken: oldDecision ? old?.updateToken : null
        }];
    }));
    const byKey = new Map([...files.values()].map(file => [file.key, file]));
    const remap = id => byKey.get(previous?.files.get(id)?.key)?.id;
    const picked = previous ? [...previous.picked].map(remap) : [];
    let undo = previous?.undo || null;
    if (previous?.undo) {
        const deepChanged = new Set(data.deepChangedKeys || []);
        const entries = previous.undo.entries.filter(entry => !deepChanged.has(previous.files.get(entry.id)?.key))
            .map(entry => ({ ...entry, id: remap(entry.id) })).filter(entry => entry.id > 0);
        undo = entries.length ? { ...previous.undo, entries } : null;
    }
    const libraryCourses = data.libraryCourses ?? previous?.libraryCourses ?? [];
    if (Array.isArray(data.cachedCourseIds)) {
        const cached = new Set(data.cachedCourseIds);
        for (const course of data.courses || []) {
            if (cached.has(course.id)) state.organizerCached.add(course.id);
            else state.organizerCached.delete(course.id);
        }
    }
    state.review = {
        ...data, libraryCourses, libraryPersistent: data.libraryPersistent ?? previous?.libraryPersistent ?? false,
        files, checks, knownKeys, picked: new Set(picked.filter(id => id > 0 && files.has(id))),
        undo, scanLine: previous?.scanning ? previous.scanLine : '',
        activityNotices: Array.isArray(data.activityNotices) ? data.activityNotices : previous?.activityNotices || []
    };
    deep.manualNotes.clear();
    for (const file of files.values()) if (typeof file.deepNote === 'string') deep.manualNotes.set(file.key, file.deepNote);
    if (previous)
        invalidateChangedLibraryPaths(state.review, previous.libraryCourses, libraryCourses);
    for (const file of files.values()) if (!file.pendingMetadata) knownKeys.add(file.key);
    if (!state.libraryCourse || !reviewCourses(state.review).some(course => String(course.id) === String(state.libraryCourse)))
        state.libraryCourse = reviewCourses(state.review)[0]?.id ?? null;
    const showLocations = reply && request.locationSetup && request.navigate && state.view === 'courses';
    if (reply) finishOrganizerRequest();
    renderOrganizerEntry();
    if (data.open && state.view !== 'review' && (reply ? request.navigate : !data.fromSidebar)) show('review');
    renderReview();
    if (showLocations && state.view === 'review' && !$('libraryPanel').hidden) {
        $('libraryPanel').open = true;
        $('libraryPanel').querySelector('summary').focus();
    }
    updateCoursesSurface();
    updateCourseActions();
    if (!data.skipLibraryRefresh) requestLibraryRefresh(state.review);
    applyPendingLibraryStatus();
}

function receiveActivityNotices(data) {
    if (!data || !Array.isArray(data.notices)) return;
    const review = state.review;
    if (review && review.id === data.reviewId && review.revision === data.revision) {
        review.activityNotices = data.notices;
        renderActivityNotices(review);
    }
    const pending = state.pendingReview;
    if (pending && pending.id === data.reviewId && pending.revision === data.revision)
        state.pendingReview = { ...pending, activityNotices: data.notices };
}

function applyPendingReview() {
    if (reviewDrag || state.picking || pendingCategory) return;
    if (state.pendingReview) {
        const pending = state.pendingReview;
        state.pendingReview = null;
        if (state.review?.id === pending.id && state.review.revision <= pending.revision) receiveReview(pending);
    }
    applyPendingLibraryConfiguration();
    applyPendingLibraryStatus();
}


function filteredFiles() {
    const filter = $('reviewFilter').value;
    const words = searchTerms('reviewSearch');
    const files = [...(state.review?.files.values() || [])];
    if (filter === 'all' && !words.length) return files;
    const spec = categorySpecForKey(filter);
    const courseNames = words.length ? new Map(reviewCourses(state.review).map(c => [String(c.id), c.name])) : null;
    return files.filter(file => {
        const matches = filter === 'all' || (filter === 'updates' ? hasRemoteUpdate(file) : filter === 'pending'
            ? file.needsReview && !file.manual && !file.pendingMetadata : spec && fileMatchesCategory(file, spec));
        if (!matches || !words.length) return matches;
        const text = searchText([file.fileName, file.section, file.sourceFolder, file.zipPath, file.zipParent,
            file.course || courseNames.get(String(file.courseId))].join(' '));
        return words.every(word => text.includes(word));
    });
}

// Only the currently displayed rows are eligible for reuse. A fresh host snapshot
// replaces file objects even when their presentation and stable identities match.
function reconcileReviewRows(list, review, files) {
    if (!files.length) {
        const reason = review.scanning ? L('review.scanning') : !review.files.size ? L('review.noDownloadable') :
            $('reviewSearch').value.trim() ? L('search.noFiles') : L('review.emptyCategory');
        list.replaceChildren(element('p', 'plain-empty', reason));
        return;
    }
    const library = hasLibraryPaths(review);
    const multi = Boolean(review.semester || reviewCourses(review).length > 1);
    const existing = new Map();
    for (const row of Array.from(list.children)) {
        if (row.reviewSignature) existing.set(Number(row.dataset.file), row);
        else row.remove();
    }
    const rows = files.map(file => {
        const signature = JSON.stringify([review.id, uiLanguage, file.id, file.key, file.fileName, file.courseId,
            multi && (file.course || courseName(file.courseId)), file.section, file.sourceFolder, file.pendingMetadata,
            file.category, categoryLabel(file), file.manual, file.needsReview, file.weekName, libraryCourseConfig(file.courseId)?.prefixDownloadWeek,
            file.zipPath, file.zipParent, file.zipMessage, file.zipState, file.zipOriginalOnly, file.zipState && review.zipBusy,
            library, library && review.libraryStatus?.checking, library && review.scanning, file.libraryStatus,
            file.libraryCheckingStatus, file.updateMode, file.updateToken]);
        let row = existing.get(file.id);
        if (row?.reviewSignature === signature) {
            existing.delete(file.id);
            const check = row.querySelector('input');
            const checked = Boolean(file.checked && !check.disabled);
            if (check.checked !== checked) check.checked = checked;
            if (row.dataset.picked !== String(review.picked.has(file.id))) paintPicked(row);
        } else {
            row = makeReviewRow(file);
            row.reviewSignature = signature;
        }
        return row;
    });
    for (const row of existing.values()) row.remove();
    let cursor = list.firstChild;
    const additions = document.createDocumentFragment();
    for (const row of rows) {
        if (row === cursor) {
            if (additions.firstChild) list.insertBefore(additions, cursor);
            cursor = cursor.nextSibling;
        } else additions.append(row);
    }
    if (additions.firstChild) list.append(additions);
}

function renderReview() {
    const review = state.review;
    if (!review) return;
    if (reviewDrag?.review === review) {
        // Holding a row already defers incoming catalog snapshots. Also defer view-only redraws
        // (such as a queued library repaint) so the source and its placeholder stay connected.
        reviewDrag.redraw = true;
        return;
    }
    if (reviewDrag) endReviewDrag();
    const counts = renderCategoryControls();
    renderLibraryPanel();
    $('scanFailures').hidden = !review.failures?.length;
    setText($('scanFailuresTitle'), L('review.scanFailureCount', review.failures?.length || 0));
    $('scanFailureList').replaceChildren(...(review.failures || []).map(item => element('li', '', L('common.withDetail', item.item, item.reason))));

    const list = $('reviewList');
    const scroll = list.scrollTop;
    const activeId = document.activeElement?.id;
    const files = filteredFiles();
    stopReviewRowMotion();
    reconcileReviewRows(list, review, files);
    list.scrollTop = scroll;
    if (activeId && /^(file|check)-[0-9]+$/.test(activeId)) ($(activeId) || $('reviewFilter')).focus({ preventScroll: true });
    if (reviewMenu) {
        const target = files.find(file => file.key === reviewMenu.key && !file.pendingMetadata &&
            (canPreviewFile(file) || categorySpecs.some(spec => categoryTargetAvailable(file, spec))));
        if (target && reviewMenu.reviewId === review.id) {
            const anchor = $(`file-${target.id}`);
            reviewMenu = { ...reviewMenu, fileId: target.id, anchor,
                focus: reviewMenu.focus?.id.startsWith('check-') ? $(`check-${target.id}`) : anchor };
            anchor.setAttribute('aria-expanded', 'true');
            populateReviewMenu(target, reviewMenu.submenuOpen);
        } else closeReviewMenu();
    }
    renderReviewControls(files, counts);
}


function fileDisclosure(label, text) {
    const disclosure = element('details', 'file-disclosure');
    disclosure.append(element('summary', '', L(label)), element('span', '', text));
    return disclosure;
}

function makeReviewRow(file) {
    const review = state.review;
    const libraryEnabled = hasLibraryPaths(review);
    const row = element('div', 'review-columns review-row');
    row.dataset.file = file.id;
    if (canPreviewFile(file)) row.dataset.previewable = 'true';
    row.dataset.library = String(libraryEnabled);
    const check = element('input');
    check.type = 'checkbox';
    check.id = `check-${file.id}`;
    const canDownload = canCheckFile(file);
    const canSelect = canSelectMissing(file) || canDownload;
    check.checked = Boolean(file.checked && canSelect);
    check.disabled = !canSelect;
    setCopy(check, 'aria-label', L(canDownload ? 'review.checkFile' : canSelect ? 'review.checkPendingFile' : 'review.checkUnavailableFile', file.fileName));
    const checkTarget = element('label', 'check-target');
    checkTarget.append(check);
    check.addEventListener('change', () => {
        const current = state.review?.files.get(file.id);
        if (current) setReviewCheck(current, check.checked);
        renderReviewControls();
    });

    const select = button('', () => togglePicked(file.id, row), 'file-button', `file-${file.id}`);
    if (!file.pendingMetadata) {
        select.setAttribute('aria-haspopup', 'menu');
        select.setAttribute('aria-expanded', 'false');
        setCopy(select, 'title', canPreviewFile(file) ? L('review.rowMenuPreview') : L('review.rowMenu'));
    }
    const location = [review.semester || reviewCourses(review).length > 1 ? file.course || courseName(file.courseId) : null,
        file.section, file.sourceFolder].filter(Boolean).join(' / ');
    const name = element('span', 'file-name', file.fileName);
    name.title = file.fileName;
    select.append(name);
    if (location) {
        const context = element('span', 'file-context', location);
        context.title = location;
        select.append(context);
    }
    if (!file.pendingMetadata && file.updateMode !== 'Replace' && file.weekName && libraryCourseConfig(file.courseId)?.prefixDownloadWeek)
        select.append(element('small', 'file-save-name', L('review.weekFileName', file.weekName)));
    const handle = element('span', 'drag-handle');
    handle.hidden = Boolean(file.pendingMetadata);
    handle.setAttribute('aria-hidden', 'true');
    setCopy(handle, 'title', L('drawer.dropTarget'));
    const fileCell = element('div', 'review-file-cell');
    const fileMain = element('div', 'review-file-main');
    fileMain.append(select);
    if (file.fileName?.length > 48) fileMain.append(fileDisclosure('review.fullName', file.fileName));
    if (file.zipPath)
        fileMain.append(element('span', 'zip-origin', L('zip.sourceFile', file.zipParent || L('zip.archive'), file.zipPath)));
    if (file.zipMessage)
        fileMain.append(element('span', 'zip-state-message', file.zipMessage));
    const zipActions = makeZipActions(file);
    if (zipActions) fileMain.append(zipActions);
    fileCell.append(handle, fileMain);
    const category = element('span', 'category-cell');
    category.append(element('span', 'pill', categoryLabel(file)));
    const needsReview = !file.manual && file.needsReview;
    if (file.pendingMetadata) category.append(element('span', 'pill needs-review', L('review.pendingMetadata')));
    else if (needsReview) category.append(element('span', 'pill needs-review', L('category.reviewNeeded')));
    const status = libraryEnabled ? makeLibraryStatusCell(file) : null;
    row.append(checkTarget, fileCell, category);
    if (status) row.append(status);
    row.addEventListener('click', event => {
        if (!event.target.closest('button, label, details, .drag-handle')) togglePicked(file.id, row);
    });
    paintPicked(row);
    return row;
}


$('reviewSearch').oninput = () => changeReviewFilter($('reviewFilter').value);
$('showAllFiles').onclick = () => {
    $('reviewSearch').value = '';
    changeReviewFilter('all');
    $('reviewSearch').focus();
};
$('reviewFilter').onchange = e => changeReviewFilter(e.target.value);

$('scanAction').onclick = () => {
    if (!state.review) return;
    if (state.review.scanning) send('stopScan');
    else if (!canUseMoodle()) send('refresh');
    else send('retryScan', { reviewId: state.review.id });
};
