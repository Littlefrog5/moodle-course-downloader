'use strict';

let categoryDrawerOpen = false;
const folderButtons = new Map();
let categorySpecs = [];

function reviewLibraryCourses(review = state.review) {
    return review?.libraryCourses || [];
}

function reviewCourses(review = state.review) {
    if (review?.courses?.length) return review.courses;
    const configured = reviewLibraryCourses(review).map(item => ({
        id: item.courseId ?? item.id, name: item.name || item.courseName || item.courseId || item.id
    }));
    if (configured.length) return configured;
    const files = [...(review?.files?.values() || [])];
    const seen = new Map();
    for (const file of files) if (file.courseId != null && !seen.has(String(file.courseId)))
        seen.set(String(file.courseId), { id: file.courseId, name: file.courseName || file.course || String(file.courseId) });
    return [...seen.values()];
}

function courseName(courseId, review = state.review) {
    return reviewCourses(review).find(course => String(course.id) === String(courseId))?.name || (courseId ? String(courseId) : L('course.generic'));
}

function hasLibraryPaths(review = state.review) {
    return !review?.semester && reviewLibraryCourses(review).some(course =>
        Boolean(course.rootDirectory) || (course.categories || []).some(category => Boolean(category.directory || category.effectiveDirectory)));
}

function categoryFilterKey(courseId, id) { return `custom:${JSON.stringify([String(courseId), String(id)])}`; }

function getCategorySpecs(review = state.review) {
    const specs = [...categories].map(([id, description]) => ({ key: id, id, label: id, description, custom: false, courseId: null }));
    for (const course of reviewLibraryCourses(review)) for (const category of course.categories || []) {
        const courseId = course.courseId ?? course.id;
        if (courseId == null || category.id == null) continue;
        if (categories.has(String(category.id))) continue;
        specs.push({
            key: categoryFilterKey(courseId, category.id), id: category.id, label: category.name,
            custom: true, courseId, courseName: courseName(courseId, review)
        });
    }
    return specs;
}

function categorySpecForKey(key) { return categorySpecs.find(spec => spec.key === key); }

function setCategoryDrawerOpen(open) {
    categoryDrawerOpen = Boolean(open);
    if (!categoryDrawerOpen && $('categoryDrawerPanel').contains(document.activeElement))
        $('categoryDrawerToggle').focus({ preventScroll: true });
    $('categoryDrawer').dataset.open = String(categoryDrawerOpen);
    $('categoryDrawerPanel').inert = !categoryDrawerOpen;
    $('categoryDrawerToggle').setAttribute('aria-expanded', String(categoryDrawerOpen));
    setCopy($('categoryDrawerToggle'), 'aria-label', categoryDrawerOpen ? L('drawer.collapse') : L('drawer.expand'));
}

function clearCategoryDropFeedback() {
    clearTimeout(dropFeedbackTimer);
    dropFeedbackTimer = null;
    dropAnimation?.cancel();
    dropAnimation = null;
    $('categoryDropFeedback').hidden = true;
}

function showCategoryDropFeedback(count, category) {
    clearCategoryDropFeedback();
    const feedback = $('categoryDropFeedback');
    setText(feedback, L('category.moved', count, category));
    feedback.hidden = false;
    if (!reduceMotion.matches) dropAnimation = feedback.animate(
        [{ opacity: .18, transform: 'translateX(10px)' }, { opacity: 1, transform: 'none' }],
        { duration: 230, easing: 'cubic-bezier(.16, 1, .30, 1)' });
    dropFeedbackTimer = setTimeout(clearCategoryDropFeedback, 1600);
}

new ResizeObserver(() => {
    const footer = $('reviewFooter').getBoundingClientRect();
    if (footer.height > 0) $('mainContent').parentElement.style.setProperty('--review-dock-clearance', `${Math.ceil(innerHeight - footer.top + 6)}px`);
}).observe($('reviewFooter'));

function fileMatchesCategory(file, spec) {
    return spec.custom
        ? String(file.courseId) === String(spec.courseId) && String(file.category) === String(spec.id)
        : String(file.category) === String(spec.id);
}

function categoryLabel(file) {
    const spec = categorySpecs.find(item => String(item.id) === String(file.category) &&
        (!item.custom || String(item.courseId) === String(file.courseId)));
    return spec?.label || (file.category ? String(file.category) : L('category.unclassified'));
}

function canMoveIdsToCategory(ids, spec) {
    const sourceIds = [...ids];
    if (!spec || !canReclassify()) return false;
    const files = sourceIds.map(id => state.review?.files.get(id)).filter(Boolean);
    if (!files.length || files.length !== sourceIds.length || files.some(file => file.pendingMetadata)) return false;
    if (spec.custom && files.some(file => String(file.courseId) !== String(spec.courseId))) return false;
    return files.some(file => categoryTargetAvailable(file, spec));
}

function categoryTargetAvailable(file, spec) {
    return Boolean(file && spec && !file.pendingMetadata &&
        (!spec.custom || String(file.courseId) === String(spec.courseId)) &&
        !(fileMatchesCategory(file, spec) && (file.manual || !file.needsReview)));
}

function canPreviewFile(file) {
    if (!file || file.pendingMetadata) return false;
    const name = String(file.fileName || '');
    const extension = name.slice(name.lastIndexOf('.')).toLowerCase();
    return ['.pdf', '.png', '.jpg', '.jpeg', '.gif', '.bmp', '.webp', '.pptx', '.docx', '.xlsx'].includes(extension);
}

function hasRemoteUpdate(file) {
    return !file.pendingMetadata && (['UpdateAvailable', 'Conflict'].includes(file.libraryStatus?.status) ||
        file.libraryStatus?.contentCheck === 'Different');
}

function reviewCategoryCounts(review) {
    const counts = new Map(categorySpecs.map(spec => [spec.key, 0]));
    for (const file of review.files.values()) {
        const key = categories.has(file.category) ? file.category : categoryFilterKey(file.courseId, file.category);
        if (counts.has(key)) counts.set(key, counts.get(key) + 1);
    }
    return counts;
}

function renderCategoryControls() {
    const review = state.review;
    categorySpecs = getCategorySpecs(review);
    const current = $('reviewFilter').value || 'all';
    const libraryFilters = hasLibraryPaths(review) ? [['updates', L('category.pendingUpdates')]] : [];
    const options = [['all', L('category.allMaterials')], ['pending', L('category.reviewNeeded')], ...libraryFilters, ...categorySpecs.map(spec => [spec.key,
        spec.custom && reviewCourses(review).length > 1 ? `${spec.label} · ${spec.courseName}` : spec.label])];
    setOptions($('reviewFilter'), options, options.some(([value]) => value === current) ? current : 'all');
    $('categoryFolders').replaceChildren();
    $('reviewFilterChips').replaceChildren();
    folderButtons.clear();

    const files = [...(review?.files.values() || [])];
    const counts = reviewCategoryCounts(review);
    const filters = [
        { key: 'all', label: L('common.all'), count: files.length },
        { key: 'pending', label: L('category.reviewNeeded'), count: files.filter(file => file.needsReview && !file.manual && !file.pendingMetadata).length },
        ...libraryFilters.map(([key, label]) => ({ key, label, count: files.filter(hasRemoteUpdate).length })),
        ...categorySpecs.map(spec => ({ key: spec.key, label: spec.custom && reviewCourses(review).length > 1
            ? `${spec.label} · ${spec.courseName}` : spec.label, count: counts.get(spec.key) }))
    ];
    for (const filter of filters) {
        const chip = button('', () => changeReviewFilter(filter.key), 'review-filter-chip');
        chip.dataset.filter = filter.key;
        chip.setAttribute('aria-pressed', String($('reviewFilter').value === filter.key));
        chip.append(copyNode(filter.label));
        chip.append(element('span', 'chip-count', String(filter.count)));
        $('reviewFilterChips').append(chip);
    }

    for (const spec of categorySpecs) {
        const folder = button('', () => useCategory(spec.key), 'category-folder', spec.custom ? '' : `folder${spec.id}`);
        folder.dataset.dropCategory = spec.key;
        const symbol = element('i', 'folder-symbol icon-folder');
        symbol.setAttribute('aria-hidden', 'true');
        const name = element('span', 'folder-name');
        const count = element('span', 'folder-count', String(counts.get(spec.key)));
        name.append(element('strong', '', spec.custom ? spec.label : spec.id),
            element('small', '', spec.custom ? spec.courseName : spec.description));
        folder.append(symbol, name, count);
        folderButtons.set(spec.key, { folder, count, spec });
        $('categoryFolders').append(folder);
    }
    renderActivityNotices(review);
    renderZipControls(review);
    return counts;
}


function paintPicked(row) {
    const picked = state.review.picked.has(Number(row.dataset.file));
    row.dataset.picked = String(picked);
    row.querySelector('.file-button').setAttribute('aria-pressed', String(picked));
}

function togglePicked(id, row) {
    if (id < 0 || !canReclassify() || state.review.files.get(id)?.pendingMetadata) return;
    const picked = state.review.picked;
    if (!picked.delete(id)) picked.add(id);
    paintPicked(row);
    renderReviewControls();
}

function pickVisible(value) {
    const picked = state.review?.picked;
    if (!picked || (value && !canReclassify())) return;
    picked.clear();
    if (value) for (const file of filteredFiles()) if (!file.pendingMetadata) picked.add(file.id);
    for (const row of $('reviewList').querySelectorAll('[data-file]')) paintPicked(row);
    renderReviewControls();
}

function changeReviewFilter(filter) {
    if (!state.review) return;
    if (reviewDrag) endReviewDrag();
    closeReviewMenu();
    state.review.picked.clear();
    $('reviewFilter').value = filter;
    $('reviewList').scrollTop = 0;
    renderReview();
}

function canReclassify() {
    const review = state.review;
    return Boolean(review && !pendingCategory && !state.picking && !review.zipBusy);
}

function updateCategoryTargetStates() {
    const review = state.review;
    const drag = reviewDrag?.active && reviewDrag.review === review ? reviewDrag : null;
    const movingIds = drag ? drag.ids : [...(review?.picked || [])];
    for (const { folder, spec } of folderButtons.values()) {
        folder.disabled = Boolean(state.picking || pendingCategory) || (movingIds.length > 0 && !canMoveIdsToCategory(movingIds, spec));
        folder.dataset.target = String(movingIds.length > 0);
    }
}

function useCategory(categoryKey) {
    const review = state.review;
    if (!review) return;
    const picked = review.picked;
    if (!picked.size) {
        if (state.picking) return;
        changeReviewFilter($('reviewFilter').value === categoryKey ? 'all' : categoryKey);
        return;
    }
    if (!canReclassify()) return;
    moveReviewFiles(picked, categoryKey);
}

function setClassification(file, category, manual) {
    Object.assign(file, { category, manual, libraryStatus: null, libraryCheckingStatus: null, updateMode: null, updateToken: null });
    if (manual) state.overrides.set(file.key, category);
    else state.overrides.delete(file.key);
}

function saveClassification(changes, undo, previous) {
    const review = state.review;
    clearCategoryDropFeedback();
    const requestId = ++nextWriteRequest;
    const revision = review.revision;
    const timer = setTimeout(() => finishClassification({ requestId, message: L('catalog.unconfirmed') }), 30000);
    pendingCategory = { requestId, revision, review, undo, previous, timer };
    renderReview();
    const message = send('catalogOverrides', { requestId, reviewId: review.id, revision, changes });
    if (message) finishClassification({ requestId, message });
}

function finishClassification(data) {
    const pending = pendingCategory;
    if (!pending || data.requestId !== pending.requestId ||
        (data.reviewId != null && (data.reviewId !== pending.review.id || data.revision !== pending.revision))) return;
    clearTimeout(pending.timer);
    pendingCategory = null;
    const { review, undo, previous } = pending;
    if (review !== state.review) return;
    if (data.saved) {
        review.undo = undo;
        renderReviewControls();
        if (undo) showCategoryDropFeedback(undo.entries.length, undo.category);
        else toast(L('review.undoDone'));
        if (!data.persistent) toast(L('catalog.sessionOnly'));
    } else {
        for (const entry of previous) {
            const file = review.files.get(entry.id);
            const manual = data.overrides ? Object.hasOwn(data.overrides, file.key) : entry.manual;
            const category = data.overrides ? (data.overrides[file.key] ?? file.baseCategory) : entry.category;
            setClassification(file, category, manual);
            if (category === entry.category) Object.assign(file, entry.status);
        }
        renderReview();
        toast(data.message || L('catalog.overrideSaveFailed'));
    }
    applyPendingReview();
}

function priorClassification({ id, category, manual, libraryStatus, libraryCheckingStatus, updateMode, updateToken }) {
    return { id, category, manual, status: { libraryStatus, libraryCheckingStatus, updateMode, updateToken } };
}

function moveReviewFiles(ids, categoryKey) {
    const target = categorySpecForKey(categoryKey);
    if (!canReclassify() || !target || !folderButtons.has(categoryKey)) return;
    const review = state.review;
    const entries = [];
    const changes = [];
    for (const id of ids) {
        review.picked.delete(id);
        const file = review.files.get(id);
        if (!file || file.pendingMetadata || (target.custom && String(file.courseId) !== String(target.courseId)) ||
            (fileMatchesCategory(file, target) && (file.manual || !file.needsReview))) continue;
        entries.push(priorClassification(file));
        setClassification(file, target.id, true);
        changes.push({ key: file.key, category: target.id });
    }
    if (entries.length) saveClassification(changes, { entries: entries.map(({ id, category, manual }) =>
        ({ id, category, manual })), category: target.label }, entries);
    else { toast(L('category.alreadyMoved', target.label)); renderReview(); }
}


function paintOrganizeHint() {
    const drag = reviewDrag?.active ? reviewDrag : null;
    const picked = state.review?.picked.size || 0;
    setText($('moveCount'), picked ? L('review.pickedCount', picked) : '');
    setText($('categoryDragStatus'), drag ? (drag.category
        ? L('drawer.dropInto', categorySpecForKey(drag.category)?.label || drag.category) : L('drawer.dropOrCancel')) : '');
}

function undoMove() {
    const review = state.review;
    if (!review?.undo || !canReclassify()) return;
    clearCategoryDropFeedback();
    const changes = [];
    const previous = [];
    for (const { id, category, manual } of review.undo.entries) {
        const file = review.files.get(id);
        if (file) {
            previous.push(priorClassification(file));
            setClassification(file, category, manual);
            changes.push({ key: file.key, category: manual ? category : null });
        }
    }
    if (changes.length) saveClassification(changes, null, previous);
    $('reviewFilter').focus({ preventScroll: true });
}


$('categoryDrawerToggle').onclick = () => setCategoryDrawerOpen(!categoryDrawerOpen);

$('selectMoveRows').onclick = () => pickVisible(true);
$('clearMoveRows').onclick = () => pickVisible(false);

$('undoMove').onclick = undoMove;
