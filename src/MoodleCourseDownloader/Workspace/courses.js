'use strict';

function onSession(data) {
    if (data.status === 'loading') endReviewDrag();
    state.session = data;
    firstRunSessionChanged(data);
    const status = { loading: L('session.connecting'), ready: L('session.connected'), empty: L('session.connected'), signin: L('session.signInRequired'), unavailable: L('session.connectionFailed') };
    setText($('accountName'), data.manual ? L('session.manualAccount') : data.defaultAccount || 'Moodle');
    setText($('connectionStatus'), status[data.status] || 'Moodle');
    $('sessionDot').classList.toggle('connected', Boolean(data.hasSession));
    updateCoursesSurface();
    if (data.status === 'ready' && state.courseId && !state.directories.has(state.courseId)) requestDirectory(state.courseId);
    else updateCourseActions();
    if (state.review) renderReviewControls();
    renderOrganizerEntry(true);
    if (!working()) renderDownload();
    if (data.status !== 'loading' && state.pendingCoursePreview) {
        const { course, activity } = state.pendingCoursePreview;
        cancelQueuedCoursePreview();
        if (state.view === 'courses' && state.courseId === course) requestCoursePreview(course, activity);
    }
}

function onCourses(data) {
    const included = new Set(data.courses.map(course => course.id));
    for (const id of state.directories.keys()) if (!included.has(id)) state.directories.delete(id);
    for (const id of state.directoryPending) if (!included.has(id)) state.directoryPending.delete(id);
    for (const id of state.organizerCached) if (!included.has(id)) state.organizerCached.delete(id);
    for (const id of state.checkedActivities.keys()) if (!included.has(id)) state.checkedActivities.delete(id);
    state.courses = data.courses;
    rebuildOrganizerCourses();
    state.semesterNow = data.semesterNow;
    state.semesterTotal = data.semesterTotal;
    const year = state.filtersInitialized ? $('yearFilter').value : data.startupSemester?.slice(0, 4) || '';
    const term = state.filtersInitialized ? $('termFilter').value : data.startupSemester || '';
    const terms = state.courses.map(course => course.semester).filter(Boolean);
    const years = [...new Set(terms.map(term => term.slice(0, 4)))].sort().reverse();
    setOptions($('yearFilter'), [['', L('course.allYears')], ...years.map(value => [value, value])], year);
    updateTermOptions(term);
    state.filtersInitialized = true;
    renderCourseList();
    updateCoursesSurface();
    renderOrganizerEntry(true);
    if (state.view === 'settings') send('settings');
}

function updateTermOptions(chosen) {
    const year = $('yearFilter').value;
    const terms = [...new Set(state.courses.map(course => course.semester)
        .filter(term => term && (!year || term.startsWith(year + '/'))))].sort().reverse();
    const items = [['', L('course.allTerms')], ...terms.map(term => [term, term])];
    if (!year && state.courses.some(course => !course.semester)) items.push(['other', L('course.noTerm')]);
    setOptions($('termFilter'), items, chosen);
}

function updateCoursesSurface() {
    renderFirstRun();
    const hasCourses = state.courses.length > 0;
    const session = state.session;
    const inlineLogin = firstRun.visible && firstRun.step === 'account' && session.status === 'signin' && !hasCourses;
    const hasCached = hasCourses && !session.hasSession;
    const line = hasCached && ['loading', 'unavailable', 'signin'].includes(session.status)
        ? L('session.cachedNotice', session.message || '') : inlineLogin && session.message?.key === 'session.signInHelp' ? '' : session.message || '';
    $('sessionNotice').hidden = !line;
    setText($('sessionNotice'), line);
    const busy = session.status === 'loading' || working() || Boolean(state.review?.scanning);
    $('courseGrid').hidden = !hasCourses;
    $('courseEmpty').hidden = hasCourses || inlineLogin;
    $('semesterStrip').hidden = !hasCourses || !state.semesterNow;
    setText($('semesterDetails'), L('course.termCount', state.semesterNow || '', state.semesterTotal));
    const cachedSemester = state.courses.some(course => course.semester === state.semesterNow && state.directories.has(course.id));
    $('organizeSemester').disabled = !state.semesterTotal || !(canUseMoodle() || cachedSemester) || organizerSwitchBusy();
    $('archiveSemester').disabled = !state.semesterTotal || !canUseMoodle() || organizerSwitchBusy();
    $('refresh').disabled = $('login').disabled = busy;
    setText($('refresh'), session.status === 'unavailable' ? L('common.retry') : L('course.refresh'));
    setText($('login'), session.hasSession ? L('session.signInAgain') : L('session.signIn'));
    $('login').classList.toggle('primary', !session.hasSession);
    setText($('courseEmptyTitle'), ({ loading: L('course.loading'), empty: L('course.none'), signin: L('course.signInToView'), unavailable: L('course.unavailable') })[session.status] || L('course.none'));
}

function searchText(value) {
    return String(value ?? '').normalize('NFKC').toLowerCase();
}

function searchTerms(field) {
    const query = searchText($(field).value).trim();
    return query ? query.split(/\s+/) : [];
}

function renderCourseList(localSearch = false) {
    const year = $('yearFilter').value;
    const term = $('termFilter').value;
    const inTerm = state.courses.filter(course => (!year || course.semester?.startsWith(year + '/')) &&
        (!term || (term === 'other' ? !course.semester : course.semester === term)));
    const words = searchTerms('courseSearch');
    const displayed = words.length ? inTerm.filter(course => {
        const text = searchText([course.name, course.semester, course.id].join(' '));
        return words.every(word => text.includes(word));
    }) : inTerm;
    // Typing is a local list operation. Only an explicit choice opens another directory.
    if (!localSearch && !inTerm.some(course => course.id === state.courseId)) {
        cancelQueuedCoursePreview();
        clearCourseReveal();
        state.courseId = (displayed[0] || inTerm[0])?.id ?? null;
        send('selectCourse', { course: state.courseId });
    }
    setText($('filterCount'), displayed.length === state.courses.length ? L('course.filteredCount', displayed.length) :
        L('course.filteredTotal', displayed.length, state.courses.length));
    const fragment = document.createDocumentFragment();
    for (const course of displayed) {
        const row = button('', () => selectCourse(course.id), 'course-entry');
        row.dataset.course = course.id;
        row.setAttribute('aria-current', String(course.id === state.courseId));
        const details = course.semester ? (course.inferredFromDates ? L('course.inferredTerm', course.semester) : course.semester) : L('course.noTerm');
        row.append(element('strong', '', course.name), element('small', '', details));
        fragment.append(row);
    }
    if (!displayed.length) fragment.append(element('p', 'plain-empty', L('course.noFilterMatches')));
    $('courseList').replaceChildren(fragment);
    $('courseGrid').toggleAttribute('data-filtered-out', words.length > 0 && !displayed.some(c => c.id === state.courseId));
    if (localSearch) return;
    state.directory = state.directories.get(state.courseId) ?? (state.directoryPending.has(state.courseId) ? { course: state.courseId, loading: true } : null);
    if (!state.courseId || state.directory || !canUseMoodle()) renderDirectory();
    else requestDirectory(state.courseId);
}

function selectCourse(id) {
    $('courseGrid').removeAttribute('data-filtered-out');
    for (const row of $('courseList').querySelectorAll('button')) row.setAttribute('aria-current', String(Number(row.dataset.course) === id));
    const changed = state.courseId !== id;
    if (changed && state.view === 'courses') pendingCourseReveal = id;
    if (changed || !state.directory) requestDirectory(id);
}

function requestDirectory(course, retry = false) {
    if (state.courseId !== course) {
        cancelQueuedCoursePreview();
        send('selectCourse', { course });
    }
    state.courseId = course;
    state.directory = retry ? null : state.directories.get(course);
    if (state.directory || !canUseMoodle()) { renderDirectory(); return; }
    state.directory = { course, loading: true };
    renderDirectory();
    if (state.directoryPending.has(course)) return;
    state.directoryPending.add(course);
    send('directory', { course });
}

function stopCourseReveal() {
    courseRevealAnimation?.cancel();
    courseRevealAnimation = null;
}

function clearCourseReveal() {
    pendingCourseReveal = null;
    stopCourseReveal();
}

function renderDirectory(keepPosition = false) {
    stopCourseReveal();
    const target = $('courseDetail');
    const priorBody = keepPosition && target.querySelector('.course-detail-body');
    const oldScroll = priorBody ? priorBody.scrollTop : 0;
    const focusedActivity = keepPosition && document.activeElement?.dataset.activity;
    const collapsed = new Set(priorBody ? [...priorBody.querySelectorAll('details:not([open])')].map(group => group.dataset.section) : []);
    const course = state.courses.find(item => item.id === state.courseId);
    target.hidden = !course;
    if (!course) {
        target.replaceChildren();
        return;
    }

    const header = element('div', 'course-detail-header');
    const actions = element('div', 'actions');
    const browse = button(L('course.directory'), () => {
        if (!state.directory && canUseMoodle()) requestDirectory(course.id);
        else $('courseDetail').querySelector('.course-detail-body')?.focus();
    }, '', 'browseCourse');
    browse.setAttribute('aria-current', 'location');
    const open = button(L('course.openOnMoodle'), () => send('openCourse', { course: course.id }), 'link-button');
    const organize = button(L('review.organize'), () => openReview({ scope: 'course', course: course.id }), 'primary', 'organizeCourse');
    actions.append(browse, organize, open);
    header.append(element('h2', '', course.name), actions);

    const directory = state.directory;
    const body = element('div', 'course-detail-body scroll-list');
    body.tabIndex = 0;
    setCopy(body, 'aria-label', L('course.directoryList'));
    target.replaceChildren(header, body);
    if (directory?.loading || !directory) {
        body.append(element('p', 'muted', canUseMoodle() ? L('course.readingDirectory') : L('course.refreshForDirectory')));
    } else if (directory.error) {
        const retry = element('div', 'actions');
        retry.append(button(L('course.retryDirectory'), () => requestDirectory(course.id, true), '', 'retryDirectory'));
        body.append(element('p', 'muted', directory.error), retry);
    } else if (directory.sections.every(section => !section.items.length)) {
        body.append(element('p', 'muted', L('course.noVisibleMaterials')));
    } else {
        const checked = state.checkedActivities.get(course.id) || new Set();
        const visibleIds = new Set(directory.sections.flatMap(section => section.items.filter(item => item.canBatchDownload).map(item => item.id)));
        for (const id of checked) if (!visibleIds.has(id)) checked.delete(id);
        state.checkedActivities.set(course.id, checked);
        for (const section of directory.sections) {
            if (!section.items.length) continue;
            const group = element('details', 'course-section');
            group.dataset.section = section.name;
            group.open = !collapsed.has(section.name);
            group.append(element('summary', '', section.name));
            for (const item of section.items) group.append(activityRow(course.id, item, checked));
            body.append(group);
        }
        const footer = element('div', 'course-actions-footer');
        const count = element('span', 'muted');
        count.id = 'activityCount';
        const selected = button(L('download.selected'), () => openReview({ scope: 'selected', course: course.id, activities: [...checked] }), '', 'downloadSelected');
        const all = button(L('download.wholeCourse'), () => openReview({ scope: 'course', course: course.id }), '', 'downloadCourse');
        footer.append(count, selected, all);
        target.append(footer);
    }
    body.scrollTop = oldScroll;
    if (focusedActivity) body.querySelector(`[data-activity="${CSS.escape(focusedActivity)}"]`)?.focus({ preventScroll: true });
    updateCourseActions();

    // Consume a deliberate switch once, never on a background repaint of the same course.
    if (pendingCourseReveal === course.id && !directory?.loading) {
        pendingCourseReveal = null;
        if (directory?.sections && !directory.error && state.view === 'courses' && !reduceMotion.matches)
            courseRevealAnimation = body.animate([{ opacity: .85 }, { opacity: 1 }], { duration: 160, easing: 'ease-out' });
    }
}

function activityRow(course, item, checked) {
    const row = element('div', 'activity-row');
    const open = button(item.name, () => item.isFile ? requestCoursePreview(course, item.id) :
        send('openActivity', { course, activity: item.id }), 'item-link');
    setCopy(open, 'title', item.isFile ? L('preview.open') : L('course.openOnMoodle'));
    open.append(element('span', '', item.isFolder ? L('item.folder') : item.isFile ? L('item.file') : L('item.moodleActivity')));
    if (item.canBatchDownload) {
        const check = element('input');
        check.type = 'checkbox';
        check.dataset.activity = item.id;
        check.checked = checked.has(item.id);
        setCopy(check, 'aria-label', L('course.selectItem', item.name));
        check.addEventListener('change', () => {
            if (check.checked) checked.add(item.id);
            else checked.delete(item.id);
            updateCourseActions();
        });
        row.append(check);
    }
    row.append(open);
    return row;
}

function cancelQueuedCoursePreview() {
    if (!state.pendingCoursePreview) return;
    state.pendingCoursePreview = null;
    toast('');
}

function requestCoursePreview(course, activity) {
    if (state.organizerRequest) return;
    if (state.session.status === 'loading') {
        state.pendingCoursePreview = { course, activity };
        toast(L('preview.connecting'), true);
    } else if (!canUseMoodle()) {
        toast(L('preview.offline'));
    } else {
        send('preview', { course, activity });
    }
}

function updateCourseActions() {
    const busy = !canUseMoodle() || working();
    const opening = organizerSwitchBusy();
    if ($('organizeCourse')) $('organizeCourse').disabled = opening || (!canUseMoodle() && !state.directory?.sections);
    if ($('downloadCourse')) $('downloadCourse').disabled = busy || opening;
    if ($('retryDirectory')) $('retryDirectory').disabled = busy;
    const size = state.checkedActivities.get(state.courseId)?.size || 0;
    if ($('downloadSelected')) $('downloadSelected').disabled = busy || opening || !size;
    if ($('activityCount')) setText($('activityCount'), L('course.selectedItems', size));
}


$('refresh').onclick = () => send('refresh');
$('login').onclick = () => { $('firstRunPassword').value = ''; send('login'); };
$('catalogNoticeClose').onclick = () => showCatalogNotice(null);
$('catalogNoticeOpen').onclick = () => {
    if (organizerSwitchBusy()) return;
    if (state.catalogNotice?.course) openReview({ course: state.catalogNotice.course }, 'catalogOpen');
    showCatalogNotice(null);
};
for (const id of ['organizeSemester', 'archiveSemester']) $(id).onclick = () => openReview({ scope: 'semester' });
$('yearFilter').onchange = () => { updateTermOptions(''); renderCourseList(); };
$('termFilter').onchange = () => renderCourseList();
$('courseSearch').oninput = () => {
    $('courseList').scrollTop = 0;
    renderCourseList(true);
};
$('courseSearch').onkeydown = event => {
    if (event.key === 'Enter' && !event.isComposing) $('courseList').querySelector('button')?.click();
};
