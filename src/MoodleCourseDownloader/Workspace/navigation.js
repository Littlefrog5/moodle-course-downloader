'use strict';

function show(view, focusHeading = true) {
    const previousView = state.view;
    closeReviewMenu();
    if (view !== 'courses') {
        cancelQueuedCoursePreview();
        clearCourseReveal();
    }
    if (view !== 'review') finishReviewPreview(true);
    if (view !== 'review') {
        endReviewDrag();
        clearCategoryDropFeedback();
        setCategoryDrawerOpen(false);
    }
    if (previousView !== view) {
        if (previousView === 'courses') clearFirstRunPassword();
        rememberDeepCourse(previousView);
        if (previousView === 'deep') resetDeepHistory();
        if (view === 'deep') {
            // Do not render candidates or actions from a previous visit while waiting for the host.
            deep.list = deep.detail = null;
            deep.cachedAttempt = null;
            renderDeepList();
        }
        if (state.organizerRequest) state.organizerRequest.navigate = false;
        delete $(views.get(previousView)[0]).dataset.entering;
        $(views.get(view)[0]).dataset.entering = '';
        send('workspaceView', { view });
    }
    state.view = view;
    $('categoryDrawer').hidden = view !== 'review' || !state.review || $('reviewWorkspace').hidden || Boolean(state.organizerRequest);
    for (const [name, [panel, nav]] of views) {
        $(panel).hidden = name !== view;
        if (name === view) $(nav).setAttribute('aria-current', 'page');
        else $(nav).removeAttribute('aria-current');
    }
    renderFirstRun();
    if (focusHeading) {
        $('mainContent').scrollTop = 0;
        if (view === 'review') $('reviewScroll').scrollTop = 0;
        $(views.get(view)[2]).focus({ preventScroll: true });
    }
}

function canOpenOrganizerCourse(id) {
    return id != null && (canUseMoodle() || state.organizerCached.has(id));
}

function organizerSwitchBusy() {
    return Boolean(state.organizerRequest || state.picking || pendingCategory || state.weekRequest !== null || state.review?.zipBusy || working());
}

function courseSwitchOptions() {
    const groups = new Map();
    for (const course of state.courses) {
        const semester = course.semester || '';
        if (!groups.has(semester)) groups.set(semester, []);
        groups.get(semester).push(course);
    }
    const placeholder = option('', L('course.choose'));
    placeholder.disabled = true;
    const options = document.createDocumentFragment();
    options.append(placeholder);
    for (const semester of [...groups.keys()].sort().reverse()) {
        const group = element('optgroup');
        setCopy(group, 'label', semester || L('course.noTerm'));
        for (const course of groups.get(semester)) group.append(option(String(course.id), course.name));
        options.append(group);
    }
    return options;
}

function rebuildOrganizerCourses() {
    $('reviewCourseSwitch').replaceChildren(courseSwitchOptions());
    $('deepCourseSelect').replaceChildren(courseSwitchOptions());
}

function renderOrganizerCourseSwitch() {
    const select = $('reviewCourseSwitch');
    const request = state.organizerRequest;
    const current = state.review && !state.review.semester ? state.review.courses?.[0]?.id : null;
    const chosen = String(request?.course ?? current ?? '');
    let available = 0;
    for (const entry of select.querySelectorAll('optgroup option')) {
        const disabled = !canOpenOrganizerCourse(Number(entry.value));
        if (entry.disabled !== disabled) entry.disabled = disabled;
        if (!disabled) ++available;
    }
    const value = [...select.options].some(entry => entry.value === chosen) ? chosen : '';
    if (select.value !== value) select.value = value;
    const placeholder = state.review?.semester && !request ? L('review.archiveChooseCourse') : L('course.choose');
    setText(select.options[0], placeholder);
    select.disabled = organizerSwitchBusy() || !available;
    const title = state.review?.title;
    const subtitle = title && !request && (!value || localized(title) !== select.selectedOptions[0]?.textContent) ? title : '';
    $('reviewSubtitle').hidden = !subtitle;
    setText($('reviewSubtitle'), subtitle);
    const status = request ? L('review.opening') : !state.courses.length || canUseMoodle() || state.session.status === 'loading' ? '' :
        available ? L('review.cachedOnly') : L('review.noCachedCourse');
    const hint = $('reviewCourseSwitchStatus');
    setText(hint, status);
    hint.hidden = !status;
}

function beginReviewRequest(data, action = 'review') {
    if (organizerSwitchBusy()) return false;
    const inOrganizer = state.view === 'review';
    const restoreFocus = inOrganizer && document.activeElement === $('reviewCourseSwitch');
    if (inOrganizer) {
        closeReviewMenu();
        closeActivityDialog();
        finishReviewPreview(true);
        endReviewDrag();
        clearCategoryDropFeedback();
        setCategoryDrawerOpen(false);
    }
    const id = ++nextOrganizerRequest;
    const inDeep = action === 'deepCourseReview';
    state.organizerRequest = { id, course: data.course, restoreFocus, inDeep, navigate: !inOrganizer && !inDeep,
        locationSetup: action === 'firstRunLocations' };
    if (send(action, { ...data, inOrganizer, organizerRequestId: id })) {
        finishOrganizerRequest();
        return false;
    }
    return true;
}

function openReview(data, action) {
    if (!beginReviewRequest(data, action)) {
        renderOrganizerCourseSwitch();
        return;
    }
    renderOrganizerEntry();
    updateCoursesSurface();
    updateCourseActions();
}

function finishOrganizerRequest() {
    const restoreFocus = state.organizerRequest?.restoreFocus;
    state.organizerRequest = null;
    if (!restoreFocus || state.view !== 'review') return;
    queueMicrotask(() => {
        const select = $('reviewCourseSwitch');
        if (state.view === 'review' && !select.disabled && document.activeElement === document.body)
            select.focus({ preventScroll: true });
    });
}

function renderOrganizerEntry(open = false) {
    const review = state.review;
    const empty = !review || (review.fromSidebar && !review.scanning && !review.hasDirectory && !review.files.size);
    // Preserve the sidebar's existing default to the current home course. Never auto-replace an archive.
    if (open && !review && state.view === 'review' && canOpenOrganizerCourse(state.courseId))
        beginReviewRequest({ scope: 'course', course: state.courseId, fromSidebar: true });
    const opening = Boolean(state.organizerRequest);
    $('reviewWorkspace').hidden = empty;
    $('reviewWorkspace').inert = opening;
    $('reviewFooter').hidden = empty;
    $('reviewFooter').inert = opening;
    $('categoryDrawer').hidden = empty || state.view !== 'review' || opening;
    $('reviewEmpty').hidden = !empty;
    renderOrganizerCourseSwitch();
    if (state.view === 'deep') refreshDeepCourse();
    if (!empty) return;
    $('reviewSubtitle').hidden = true;
    const loading = state.session.status === 'loading';
    setText($('reviewEmptyTitle'), opening ? L('review.preparing') : working() ? L('review.downloading') : loading
        ? L('course.loading') : review ? L('review.noDirectory') : state.courses.length ? L('course.choose') :
            L(state.session.status === 'signin' ? 'session.signInRequired' : state.session.status === 'unavailable' ? 'course.unavailable' : 'course.none'));
    $('reviewRefreshCourses').disabled = loading || working() || opening || Boolean(review?.zipBusy);
    setText($('reviewRefreshCourses'), review && canUseMoodle() ? L('review.refresh') : L('course.refresh'));
}


const compactNavigation = matchMedia('(max-width: 760px) and (max-height: 420px)');
document.querySelector('.navigation').addEventListener('focusin', ({ target, currentTarget }) => {
    // Native Tab scrolling may leave a partially visible button clipped.
    if (compactNavigation.matches && target instanceof HTMLButtonElement && currentTarget.scrollWidth > currentTarget.clientWidth)
        target.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
});
$('navCourses').onclick = () => show('courses');
$('backToCourses').onclick = () => show('courses');
$('navReview').onclick = () => { show('review'); renderOrganizerEntry(true); };
$('reviewCourseSwitch').onchange = e => {
    const course = Number(e.target.value);
    if (state.view === 'review' && state.courses.some(item => item.id === course) && canOpenOrganizerCourse(course))
        openReview({ scope: 'course', course });
    else renderOrganizerCourseSwitch();
};

$('reviewSelectCourse').onclick = () => show('courses');
$('reviewRefreshCourses').onclick = () => {
    if (state.review && canUseMoodle()) send('retryScan', { reviewId: state.review.id });
    else send('refresh');
};
