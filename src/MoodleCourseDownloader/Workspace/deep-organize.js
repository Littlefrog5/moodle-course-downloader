'use strict';

// The host owns task state; drafts here are UI selections, never Agent-supplied actions.
const deep = {
    generation: -1, list: null, detail: null, courseId: null, taskId: null, mark: null, cachedAttempt: null,
    candidateDrafts: new Map(), applyDrafts: new Map(), applySubmission: null, manualNotes: new Map(), renderKeys: new Map()
};

function rememberDeepCourse(view) {
    if (view === 'courses') deep.courseId = state.courseId;
    else if (view === 'review') {
        // The selector already shows this explicit choice while the previous review is inert.
        if (state.organizerRequest?.course != null) {
            deep.courseId = state.organizerRequest.course;
            return;
        }
        if (!state.review) return;
        const { courses = [], semester } = state.review;
        if (!semester && courses.length === 1) deep.courseId = courses[0].id;
        // An archive is not a course selection. Keep the current course only if it belongs to it.
        else if (!courses.some(course => course.id === deep.courseId)) deep.courseId = null;
    }
}

function resetDeepState(generation) {
    resetDeepHistory();
    deep.retry = null;
    deepLabeledText('deepPreparation', '');
    Object.assign(deep, { generation, list: null, detail: null, courseId: null, taskId: null, mark: null, cachedAttempt: null, applySubmission: null });
    for (const map of [deep.candidateDrafts, deep.applyDrafts, deep.manualNotes, deep.renderKeys]) map.clear();
    if ($('deepMarkDialog').open) $('deepMarkDialog').close();
    $('deepDot').hidden = true;
    setDeepNotice('');
    for (const id of ['deepReviewRows', 'deepCandidateRows', 'deepTaskSelect']) $(id).replaceChildren();
    renderDeepList();
}

function acceptDeepMessage(data) {
    const generation = data?.identityGeneration;
    if (!Number.isSafeInteger(generation) || generation < deep.generation) return false;
    if (generation > deep.generation) resetDeepState(generation);
    return true;
}

function setDeepNotice(message) {
    const notice = $('deepNotice');
    setText(notice, message);
    notice.hidden = !message;
}

function receiveDeepNotice(data) {
    if (!acceptDeepMessage(data) || state.view !== 'deep') return;
    setDeepNotice(data.message);
    if (data.problems && data.course === deep.courseId) {
        const draft = deepCandidateDraft(data.course);
        draft.problems = new Map(data.problems.map(item => [item.key, item.issue]));
        syncDeepCandidateControls(data.course);
    }
    if (data.problems || ['deep.notice.preparing', 'deep.notice.fetching', 'deep.notice.ready',
        'deep.notice.sourcesChanged', 'deep.notice.damaged', 'deep.notice.registry', 'deep.notice.capacity', 'deep.notice.created'].includes(data.message?.key))
        deepLabeledText('deepPreparation', data.message);
}

function deepCategory(id, manifestCategories = [], courseId = deep.courseId) {
    const configured = state.review?.libraryCourses?.find(course => course.courseId === courseId)?.categories;
    return categories.get(id) || manifestCategories.find(category => category.id === id)?.name ||
        configured?.find(category => category.id === id)?.name || id || L('category.unclassified');
}

function deepLabeledText(id, value) {
    const node = $(id);
    setText(node, value);
    node.hidden = !value;
}

function deepRenderChanged(name, value) {
    const key = JSON.stringify(value);
    if (deep.renderKeys.get(name) === key) return false;
    deep.renderKeys.set(name, key);
    return true;
}

function deepOptions(id, values, chosen) {
    const select = $(id);
    if (deepRenderChanged(id, values)) setOptions(select, values, String(chosen ?? ''));
    else if (select.value !== String(chosen ?? '')) select.value = String(chosen ?? '');
}

function replaceDeepRows(id, rows, fallback) {
    const target = $(id);
    const active = target.contains(document.activeElement) ? document.activeElement : null;
    target.replaceChildren(rows);
    if (active) {
        const next = [...target.querySelectorAll('[data-deep-focus]')]
            .find(control => control.dataset.deepFocus === active.dataset.deepFocus && !control.disabled);
        (next || $(fallback)).focus({ preventScroll: true });
    }
}

function deepPhase(phase) { return L(`deep.phase.${phase}`); }
function deepReason(code) { return L(`deep.reason.${code}`); }
function currentDeepDetail() { return deep.detail?.taskId === deep.taskId ? deep.detail : null; }
function deepListMatchesReview() {
    return deep.list?.reviewId === (state.review?.id ?? 0) && deep.list.revision === (state.review?.revision ?? 0);
}

function currentDeepCourse() {
    return deepListMatchesReview() ? deep.list.courses.find(course => course.id === deep.courseId && course.available) : undefined;
}

function loadDeepCourse(cachedOnly) {
    const course = deep.courseId;
    if (state.view !== 'deep' || !deepListMatchesReview() || !deep.list.hasIdentity || !state.courses.some(item => item.id === course)) return;
    if (cachedOnly ? currentDeepCourse() || !state.organizerCached.has(course) || deep.cachedAttempt === course : !canUseMoodle()) return;
    if (!beginReviewRequest({ course, cachedOnly, identityGeneration: deep.generation }, 'deepCourseReview')) return;
    if (cachedOnly) deep.cachedAttempt = course;
    renderDeepList();
}

function refreshDeepCourse() {
    renderDeepList();
    loadDeepCourse(true);
}

function receiveDeepList(data) {
    if (!acceptDeepMessage(data) || state.view !== 'deep') return;
    deep.list = data;
    if (deep.taskId !== data.taskId) {
        deep.taskId = data.taskId;
        deep.detail = null;
    }
    refreshDeepCourse();
}

function renderDeepList() {
    const list = deep.list;
    const course = currentDeepCourse();
    const jobs = list?.jobs || [];
    $('deepRegistryNotice').hidden = !list?.registryUnavailable;
    $('deepTemporaryNotice').hidden = !(list?.hasIdentity && !list.persistent);
    $('deepTaskPanel').hidden = jobs.length === 0;
    $('deepHistory').hidden = !list?.persistent;
    deepOptions('deepTaskSelect', jobs.map(job => [job.taskId, L('deep.taskLabel', job.course, deepPhase(job.phase), job.count, job.taskId.slice(0, 8))]), deep.taskId);
    renderDeepCandidates(course);
    renderDeepDetail();
}

function deepCandidateDraft(courseId) {
    if (!deep.candidateDrafts.has(courseId)) deep.candidateDrafts.set(courseId, {
        selected: new Set(), attachments: new Set(), mode: 'content', problems: new Map(), consent: null
    });
    return deep.candidateDrafts.get(courseId);
}

function resetDeepConsent(draft) {
    draft.consent = null;
    draft.problems.clear();
    deepLabeledText('deepPreparation', '');
}

function deepBatchKey(course, draft) {
    return JSON.stringify([deep.list.reviewId, deep.list.revision, course.id,
        course.candidates.filter(item => draft.selected.has(item.key)).map(item => item.key)]);
}

function renderDeepCandidates(course) {
    const list = deep.list;
    const select = $('deepCourseSelect');
    const known = state.courses.some(item => item.id === deep.courseId);
    const value = known ? String(deep.courseId) : '';
    if (select.value !== value) select.value = value;
    select.disabled = state.courses.length === 0 || Boolean(list?.preparing);
    const openCourse = $('deepOpenCandidateCourse');
    const received = deepListMatchesReview();
    const opening = state.organizerRequest?.course === deep.courseId || (course && list?.scanning);
    const needsLoad = known && (!course || course.needsLoad);
    openCourse.hidden = !received || !needsLoad || opening;
    openCourse.disabled = !list?.hasIdentity || !canUseMoodle() || organizerSwitchBusy();
    const items = course?.candidates || [];
    const flags = items.length ? deepCandidateDraft(course.id) : null;
    if (course && deep.retry?.courseId === course.id && !opening && received && !course.needsLoad && list.canCreate) {
        const retry = deep.retry;
        deep.retry = null;
        const active = activeDeepCandidateKeys(course);
        if (!flags || course.openTask || retry.keys.some(key => !active.has(key))) {
            setDeepNotice(L('deep.retryChanged'));
        } else {
            resetDeepConsent(flags);
            flags.mode = 'content';
            flags.selected = new Set(retry.keys);
            flags.attachments.clear();
            setDeepNotice(L('deep.retryReady', flags.selected.size));
            deepLabeledText('deepPreparation', L('deep.retryReady', flags.selected.size));
            requestAnimationFrame(() => $('deepMode').focus());
        }
    }
    const help = !list ? L('deep.loading') : !known ? '' : opening || !received ? L('deep.loadingCourse') :
        needsLoad && !canUseMoodle() ? L('deep.loadNeedsSession') : needsLoad ? '' : course.openTask ? L('deep.openTask') :
        !list.canCreate ? L('deep.notReady') : !items.length ? L('deep.noCandidates', L('deep.mark')) : '';
    deepLabeledText('deepCandidateHelp', help);
    deepLabeledText('deepMissing', course?.missing ? L('deep.missing', course.missing) : '');
    $('deepCandidateRows').hidden = $('deepCreateActions').hidden = items.length === 0;
    if (deepRenderChanged('candidates', [course?.id, items])) {
        const rows = document.createDocumentFragment();
        for (const item of items) {
            const row = element('li', 'deep-row');
            const [title, check] = deepRowCheckbox(item.key, item.fileName, checked => {
                resetDeepConsent(flags);
                if (checked) flags.selected.add(item.key);
                else { flags.selected.delete(item.key); flags.attachments.delete(item.key); }
                syncDeepCandidateControls(course.id);
            });
            const meta = element('div', 'deep-row-meta');
            if (item.section) meta.append(element('small', 'deep-agent-text', item.section));
            meta.append(element('small', '', deepCategory(item.categoryId)), element('small', '', deepReason(item.reasonCode)));
            if (item.reasonCode === 'manual') {
                const edit = button(L('deep.editNote'), () => openDeepMark({ ...item, courseId: course.id }), 'link-button');
                edit.dataset.deepFocus = `${item.key}:note`;
                meta.append(edit);
            }
            row.append(title, meta);
            if (item.note) row.append(element('small', 'deep-agent-text', L('deep.noteValue', item.note)));
            if (item.canRequestAttachment) {
                const [label, attachment] = deepRowCheckbox(`${item.key}:attachment`, L('deep.requestAttachment'), checked => {
                    if (checked) flags.attachments.add(item.key);
                    else flags.attachments.delete(item.key);
                }, 'deep-row-title deep-attachment-control');
                setCopy(attachment, 'aria-label', L('deep.attachmentFor', item.fileName));
                row.append(label);
            }
            const problem = element('small', 'deep-problem');
            problem.hidden = true;
            row.append(problem);
            row.dataset.deepKey = item.key;
            check.classList.add('deep-candidate-check');
            rows.append(row);
        }
        replaceDeepRows('deepCandidateRows', rows, openCourse.hidden || openCourse.disabled ? 'deepCourseSelect' : 'deepOpenCandidateCourse');
    }
    syncDeepCandidateControls(course?.id);
}

function deepRowCheckbox(key, label, onChange, classes = 'deep-row-title') {
    const wrapper = element('label', classes);
    const input = element('input');
    input.type = 'checkbox';
    input.dataset.deepFocus = key;
    input.onchange = () => onChange(input.checked);
    wrapper.append(input, element('span', 'deep-agent-text', label));
    return [wrapper, input];
}

function canSelectDeepCandidates(course) {
    return Boolean(state.view === 'deep' && !state.organizerRequest && deep.list?.canCreate && !deep.list.preparing && !deep.list.registryUnavailable &&
        course?.candidates.length && !course.openTask);
}

function activeDeepCandidateKeys(course) { return new Set(course?.candidates.map(item => item.key)); }

function deepSelectionCount(draft, active) {
    return draft ? [...draft.selected].filter(key => active.has(key)).length : 0;
}

function changeDeepCandidateSelection(fill) {
    const course = currentDeepCourse();
    if (!canSelectDeepCandidates(course)) return;
    const draft = deepCandidateDraft(course.id);
    resetDeepConsent(draft);
    if (fill) {
        const active = activeDeepCandidateKeys(course);
        let count = deepSelectionCount(draft, active);
        for (const key of active) {
            if (count >= deep.list.maxItems) break;
            if (draft.selected.has(key)) continue;
            draft.selected.add(key);
            draft.attachments.delete(key); // Bulk selection never grants new attachment consent.
            ++count;
        }
    } else {
        draft.selected.clear();
        draft.attachments.clear();
    }
    syncDeepCandidateControls(course.id);
}

function syncDeepCandidateControls(courseId) {
    const course = currentDeepCourse();
    if (courseId !== course?.id) return;
    const list = deep.list;
    const draft = course ? deepCandidateDraft(course.id) : null;
    const active = activeDeepCandidateKeys(course);
    const count = deepSelectionCount(draft, active);
    const limit = list?.maxItems ?? 30;
    const enabled = canSelectDeepCandidates(course);
    const content = draft?.mode !== 'metadata';
    $('deepMode').value = content ? 'content' : 'metadata';
    $('deepMode').disabled = !enabled;
    $('deepConsent').hidden = !content;
    $('deepAttachAll').disabled = !enabled || !count;
    if (draft?.consent && draft.consent !== deepBatchKey(course, draft)) resetDeepConsent(draft);
    $('deepAttachAll').checked = Boolean(content && draft?.consent);
    setText($('deepConsentLabel'), L('deep.allowAll', count));
    setText($('deepModeHelp'), L(content ? 'deep.contentHelp' : 'deep.metadataHelp'));
    for (const row of $('deepCandidateRows').children) {
        const key = row.dataset.deepKey;
        const check = row.querySelector('.deep-candidate-check');
        check.checked = draft.selected.has(key);
        check.disabled = !enabled || (!check.checked && count >= limit);
        const attachment = row.querySelector('.deep-attachment-control input');
        if (attachment) {
            attachment.closest('label').hidden = content;
            attachment.checked = !content && check.checked && draft.attachments.has(key);
            attachment.disabled = content || !enabled || !check.checked;
        }
        const problem = row.querySelector('.deep-problem');
        const issue = draft.problems.get(key);
        problem.hidden = !issue;
        if (issue) setText(problem, L(issue));
    }
    const selectAll = $('deepSelectAll');
    setText(selectAll, active.size > limit ? L('deep.fillBatch', limit) : L('deep.selectAll'));
    selectAll.disabled = !enabled || count >= Math.min(active.size, limit);
    $('deepClearSelection').disabled = !enabled || count === 0;
    $('deepCreate').disabled = !enabled || count === 0 || count > limit || (content && !draft?.consent);
    setText($('deepSelectionCount'), L('deep.selected', count, limit));
}

function paintDeepPrompt() {
    const prompt = currentDeepDetail()?.prompt;
    const field = $('deepPrompt');
    const value = (uiLanguage === 'en' ? prompt?.en : prompt?.zhHans) || '';
    if (field.value !== value) field.value = value;
}

function deepReviewContext(detail = currentDeepDetail()) {
    if (!detail || !deep.list) return null;
    return { generation: deep.generation, taskId: detail.taskId, reviewId: deep.list.reviewId, revision: deep.list.revision };
}

function deepReviewContextMatches(context) {
    const detail = currentDeepDetail();
    return Boolean(context && state.view === 'deep' && deep.generation === context.generation && deep.taskId === context.taskId &&
        detail?.taskId === context.taskId && deep.list?.reviewId === context.reviewId && deep.list?.revision === context.revision &&
        deepListMatchesReview());
}

function deepApplyContextMatches(context) {
    const detail = currentDeepDetail();
    return Boolean(deepReviewContextMatches(context) && detail.phase === 'Review' && deep.list?.canCreate && !deep.list.preparing &&
        !deep.list.registryUnavailable && !state.organizerRequest && deep.list.courses.some(course => course.id === detail.courseId));
}

function deepReviewEligibleIds(detail) {
    return new Set(detail?.phase === 'Review' ? (detail.rows || [])
        .filter(item => item.decision === 'recommend' && !item.applied && !item.conflict && !item.uncertain)
        .map(item => item.itemId) : []);
}

function deepApplyDraft(context) {
    const key = JSON.stringify([context.generation, context.taskId, context.reviewId, context.revision]);
    if (!deep.applyDrafts.has(key)) deep.applyDrafts.set(key, new Set());
    return deep.applyDrafts.get(key);
}

function changeDeepReviewItem(context, itemId, checked) {
    const draft = context ? deepApplyDraft(context) : null;
    if (!deepApplyContextMatches(context) || !deepReviewEligibleIds(currentDeepDetail()).has(itemId)) {
        draft?.delete(itemId);
        syncDeepApplyControls();
        return;
    }
    if (checked) draft.add(itemId);
    else draft.delete(itemId);
    syncDeepApplyControls();
}

function changeDeepReviewSelection(selectAll) {
    const context = deepReviewContext();
    if (!deepApplyContextMatches(context)) { syncDeepApplyControls(); return; }
    const draft = deepApplyDraft(context);
    if (selectAll) for (const id of deepReviewEligibleIds(currentDeepDetail())) draft.add(id);
    else draft.clear();
    syncDeepApplyControls();
}

function toggleDeepReviewEvidence(expanded) {
    const context = deepReviewContext();
    if (!deepReviewContextMatches(context)) return;
    for (const evidence of $('deepReviewRows').querySelectorAll('.deep-evidence')) evidence.open = expanded;
    syncDeepApplyControls();
}

function renderDeepSteps(phase) {
    const steps = $('deepSteps');
    const preparing = !deep.list || (!phase && deep.taskId);
    const [index, hint] = preparing ? [-1, 'deep.loading'] : !phase ?
        [0, currentDeepCourse() ? 'deep.next.choose' : 'deep.next.open'] :
        phase === 'Failed' ? [0, 'deep.next.failed'] : phase === 'Pending' ? [1, 'deep.next.pending'] : phase === 'Running' ? [1, 'deep.next.running'] :
        phase === 'Review' ? [2, 'deep.next.review'] : phase === 'Uncertain' ? [2, 'deep.next.verify'] :
        [3, 'deep.next.finish'];
    const key = deep.list?.registryUnavailable ? 'deep.notice.registry' : hint;
    if (steps.dataset.hint === key) return;
    steps.dataset.hint = key;
    for (const [i, step] of Array.from(steps.children).entries()) {
        if (index === i && !deep.list?.registryUnavailable) step.setAttribute('aria-current', 'step');
        else step.removeAttribute('aria-current');
    }
    $('deepNext').hidden = Boolean(deep.list?.registryUnavailable);
    setText($('deepNext'), L(key));
}

function renderDeepDetail() {
    const detail = currentDeepDetail();
    renderDeepSteps(detail?.phase);
    $('deepTaskDetail').hidden = !detail;
    paintDeepPrompt();
    if (!detail) {
        $('deepReviewToolbar').hidden = true;
        syncDeepApplyControls();
        return;
    }
    if (deep.applySubmission && deep.applySubmission.taskId === detail.taskId &&
        deep.applySubmission.generation === deep.generation && deep.applySubmission.detail !== detail)
        deep.applySubmission = null;
    const context = deepReviewContext(detail);
    const writable = !deep.list?.registryUnavailable;
    const waiting = detail.phase === 'Pending' || detail.phase === 'Running';
    const review = detail.phase === 'Review';
    const sameCourse = deep.list?.courses.some(course => course.id === detail.courseId);
    const canApply = canApplyDeep(context);
    setText($('deepPhase'), deepPhase(detail.phase));
    const failed = detail.phase === 'Failed';
    $('deepRetry').hidden = !failed;
    $('deepRetry').disabled = !writable || !!deep.list?.preparing;
    $('deepCopyPrompt').hidden = $('deepPromptPanel').hidden = failed;
    setText($('deepCoverage'), L('deep.coverage', L(detail.reviewMode === 'content' ? 'deep.content' : 'deep.metadata'),
        detail.rows.filter(item => item.attachment).length, detail.total));
    setText($('deepProgressText'), L('deep.progress', detail.processedCount, detail.total));
    $('deepProgress').max = detail.total;
    $('deepProgress').value = detail.processedCount;
    $('deepStale').hidden = !detail.progressStale;
    const uncertain = detail.phase === 'Uncertain';
    deepLabeledText('deepUncertain', uncertain ? L('deep.notice.uncertain') : detail.phase === 'UncertainClosed' ? L('deep.notice.uncertainClosed') : '');
    deepLabeledText('deepIssue', detail.notice ? L(detail.notice) : '');
    deepLabeledText('deepAgentMessage', detail.statusMessage || '');
    const { applied, unresolved, conflicts, notAdopted } = detail.reviewCounts;
    deepLabeledText('deepReviewCounts', !waiting && applied + unresolved + conflicts + notAdopted > 0
        ? L('deep.counts', applied, unresolved, conflicts, notAdopted) : '');
    deepLabeledText('deepReviewPartial', applied > 0 && conflicts + notAdopted > 0
        ? L('deep.partial', applied, conflicts + notAdopted) : '');
    for (const id of ['deepImport', 'deepCancel']) $(id).hidden = !waiting;
    $('deepCancelCaution').hidden = !waiting || !writable;
    for (const id of ['deepImport', 'deepCancel', 'deepCopyPrompt', 'deepOpenDirectory', 'deepClose']) $(id).disabled = !writable;
    $('deepClose').hidden = !review && !uncertain;
    $('deepArchive').hidden = !deep.list?.persistent || !['Applied', 'Closed', 'Cancelled'].includes(detail.phase);
    $('deepArchive').disabled = !writable;
    setText($('deepClose'), L(uncertain ? 'deep.closeAfterVerify' : 'deep.close'));
    deepLabeledText('deepApplyHelp', writable && review && !canApply ? L(sameCourse ? 'deep.notice.reviewBusy' : 'deep.notice.openReview') : '');
    $('deepOpenCourse').disabled = !sameCourse && (!canOpenOrganizerCourse(detail.courseId) || organizerSwitchBusy());

    const draft = deepApplyDraft(context);
    const eligible = deepReviewEligibleIds(detail);
    for (const id of [...draft]) if (!eligible.has(id)) draft.delete(id);
    if (deepRenderChanged('review', [context.generation, context.taskId, context.reviewId, context.revision,
        review, detail.categories, detail.rows])) {
        const rows = document.createDocumentFragment();
        for (const item of detail.rows) {
            const row = element('li', 'deep-row');
            row.dataset.deepItem = item.itemId;
            row.toggleAttribute('data-conflict', item.conflict);
            if (eligible.has(item.itemId)) {
                const [label, check] = deepRowCheckbox(item.itemId, item.fileName, checked => changeDeepReviewItem(context, item.itemId, checked));
                check.dataset.deepItem = item.itemId;
                check.checked = draft.has(item.itemId);
                check.disabled = !canApply;
                row.append(label);
            } else row.append(element('strong', 'deep-agent-text', item.fileName));
            const meta = element('div', 'deep-row-meta');
            if (item.sectionName) meta.append(element('small', 'deep-agent-text', item.sectionName));
            meta.append(element('small', '', L('deep.currentCategory', deepCategory(item.currentCategoryId, detail.categories, detail.courseId))));
            if (!item.decision) meta.append(element('small', '', deepReason(item.reasonCode)));
            if (item.categoryId) meta.append(element('strong', '', L('deep.suggestedCategory', deepCategory(item.categoryId, detail.categories, detail.courseId))));
            if (item.decision === 'unresolved') meta.append(element('strong', '', L('deep.row.unresolved')));
            if (item.applied) meta.append(element('small', '', L('deep.row.applied')));
            if (item.conflict) meta.append(element('strong', '', L('deep.row.conflict')));
            if (item.uncertain) meta.append(element('strong', '', L('deep.row.uncertain')));
            row.append(meta, element('small', 'deep-agent-text', item.attachment ? L('deep.attachment.attached', item.attachment)
                : L(item.attachmentIssue || 'deep.attachment.metadata')));
            const evidenceCheckKey = detail.reviewMode === 'content' &&
                ['matched', 'mismatch', 'unverified'].includes(item.evidenceCheck) ? `deep.evidenceCheck.${item.evidenceCheck}` : '';
            if (item.reason || item.evidence || (evidenceCheckKey && item.evidenceCheck !== 'mismatch')) {
                const evidence = element('details', 'deep-evidence');
                evidence.append(element('summary', '', L('deep.evidenceDetails')));
                if (item.reason) evidence.append(element('p', 'deep-agent-text', L('deep.resultReason', item.reason)));
                if (item.evidence) evidence.append(element('p', 'deep-agent-text', L('deep.resultEvidence', item.evidence)));
                if (evidenceCheckKey && item.evidenceCheck !== 'mismatch') {
                    const checkNotice = element('small', 'deep-evidence-check', L(evidenceCheckKey));
                    checkNotice.dataset.level = item.evidenceCheck;
                    evidence.append(checkNotice);
                }
                row.append(evidence);
            }
            if (evidenceCheckKey && item.evidenceCheck === 'mismatch') {
                const checkNotice = element('p', 'notice deep-evidence-check', L(evidenceCheckKey));
                checkNotice.dataset.level = item.evidenceCheck;
                row.append(checkNotice);
            }
            rows.append(row);
        }
        replaceDeepRows('deepReviewRows', rows, 'deepTaskSelect');
    }
    const selectionActions = $('deepReviewToolbar').querySelector('.deep-review-selection');
    const evidenceActions = $('deepReviewToolbar').querySelector('.deep-review-evidence-actions');
    selectionActions.hidden = !review || eligible.size === 0;
    evidenceActions.hidden = !$('deepReviewRows').querySelector('.deep-evidence');
    $('deepReviewToolbar').hidden = detail.rows.length === 0 || (selectionActions.hidden && evidenceActions.hidden);
    syncDeepApplyControls();
}

function canApplyDeep(context = deepReviewContext()) {
    return Boolean(!deep.applySubmission && deepApplyContextMatches(context));
}

function syncDeepApplyControls() {
    const detail = currentDeepDetail();
    const context = deepReviewContext(detail);
    const eligible = deepReviewEligibleIds(detail);
    const draft = context ? deepApplyDraft(context) : new Set();
    for (const id of [...draft]) if (!eligible.has(id)) draft.delete(id);
    const selected = [...eligible].filter(id => draft.has(id)).length;
    const canApply = canApplyDeep(context);
    for (const check of $('deepReviewRows').querySelectorAll('input[type=checkbox][data-deep-item]')) {
        check.disabled = !canApply || !eligible.has(check.dataset.deepItem);
        check.checked = eligible.has(check.dataset.deepItem) && draft.has(check.dataset.deepItem);
    }
    const selectAll = $('deepReviewSelectAll');
    selectAll.checked = eligible.size > 0 && selected === eligible.size;
    selectAll.indeterminate = selected > 0 && selected < eligible.size;
    selectAll.disabled = !canApply || eligible.size === 0;
    $('deepClearReviewSelection').disabled = !canApply || selected === 0;
    const evidence = [...$('deepReviewRows').querySelectorAll('.deep-evidence')];
    $('deepExpandEvidence').disabled = !evidence.some(item => !item.open);
    $('deepCollapseEvidence').disabled = !evidence.some(item => item.open);
    for (const control of $('deepReviewRows').querySelectorAll('.verify-source')) control.disabled = Boolean(deep.applySubmission);
    const apply = $('deepApply');
    apply.hidden = detail?.phase !== 'Review';
    apply.disabled = !canApply || selected === 0;
    setText(apply, deep.applySubmission ? L('deep.applying') : selected ? L('deep.applyCount', selected) : L('deep.apply'));
    setText($('deepReviewSelectionCount'), detail ? L('deep.reviewSelected', selected, eligible.size) : '');
    $('deepTaskSelect').disabled = Boolean(deep.list?.preparing || deep.applySubmission);
}

function submitDeepApply() {
    const context = deepReviewContext();
    if (!canApplyDeep(context)) return;
    const detail = currentDeepDetail();
    const eligible = deepReviewEligibleIds(detail);
    const itemIds = [...deepApplyDraft(context)].filter(id => eligible.has(id));
    if (!itemIds.length) { syncDeepApplyControls(); return; }
    deep.applySubmission = { ...context, detail };
    syncDeepApplyControls();
    const error = sendDeepAction('deepApply', {
        taskId: context.taskId, identityGeneration: context.generation, itemIds
    });
    if (error) {
        deep.applySubmission = null;
        setDeepNotice(error);
        syncDeepApplyControls();
    }
}

function sendDeepAction(action, extra = {}) {
    if (state.view !== 'deep' || !currentDeepDetail() || deep.list?.registryUnavailable) return;
    setDeepNotice('');
    return send(action, { taskId: deep.taskId, identityGeneration: deep.generation, ...extra });
}

function openDeepMark(file) {
    if (!file || !state.review || state.view === 'deep' && (state.organizerRequest || !deepListMatchesReview())) return;
    deep.mark = { reviewId: state.review.id, revision: state.review.revision, course: file.courseId, key: file.key, identityGeneration: deep.generation };
    setText($('deepMarkFile'), file.fileName);
    $('deepMarkNote').value = deep.manualNotes.get(file.key) ?? '';
    $('deepRemoveMark').hidden = !deep.manualNotes.has(file.key);
    $('deepMarkDialog').showModal();
    $('deepMarkNote').focus();
}

function submitDeepMark(remove) {
    const mark = deep.mark;
    if (mark && state.review?.id === mark.reviewId && state.review.revision === mark.revision && deep.generation === mark.identityGeneration)
        send('deepMark', { ...mark, remove, note: $('deepMarkNote').value });
    $('deepMarkDialog').close();
}

$('navDeepOrganize').onclick = () => {
    if (state.view === 'deep') send('deepList');
    else show('deep');
};
$('deepBackToReview').onclick = () => { show('review'); renderOrganizerEntry(true); };
$('deepOpenCourse').onclick = () => {
    const course = currentDeepDetail()?.courseId;
    if (state.review && reviewCourses().some(item => item.id === course)) { show('review'); renderOrganizerEntry(true); }
    else if (canOpenOrganizerCourse(course)) openReview({ scope: 'course', course });
};
$('deepCourseSelect').onchange = event => {
    const course = Number(event.target.value);
    if (state.view === 'deep' && state.courses.some(item => item.id === course) && course !== deep.courseId) {
        deep.retry = null;
        if (deep.courseId != null) resetDeepConsent(deepCandidateDraft(deep.courseId));
        deep.courseId = course;
        deep.cachedAttempt = null;
        refreshDeepCourse();
    }
};
$('deepOpenCandidateCourse').onclick = () => loadDeepCourse(false);
$('deepMode').onchange = event => {
    const course = currentDeepCourse();
    if (!canSelectDeepCandidates(course)) return;
    const draft = deepCandidateDraft(course.id);
    resetDeepConsent(draft);
    draft.mode = event.target.value;
    draft.attachments.clear();
    syncDeepCandidateControls(course.id);
};
$('deepAttachAll').onchange = event => {
    const course = currentDeepCourse();
    if (!canSelectDeepCandidates(course)) return;
    const draft = deepCandidateDraft(course.id);
    draft.consent = event.target.checked ? deepBatchKey(course, draft) : null;
    syncDeepCandidateControls(course.id);
};
$('deepRetry').onclick = () => {
    const detail = currentDeepDetail();
    if (detail?.phase !== 'Failed' || !state.courses.some(item => item.id === detail.courseId)) {
        setDeepNotice(L('deep.retryChanged')); return;
    }
    deep.retry = { courseId: detail.courseId, keys: detail.rows.map(item => item.retryKey) };
    deep.courseId = detail.courseId;
    deep.cachedAttempt = null;
    setDeepNotice(L('deep.retryLoad'));
    refreshDeepCourse();
    if (deep.retry) $('deepCourseSelect').focus();
};
$('deepSelectAll').onclick = () => changeDeepCandidateSelection(true);
$('deepClearSelection').onclick = () => changeDeepCandidateSelection(false);
$('deepTaskSelect').onchange = event => {
    if (deep.applySubmission) { event.target.value = deep.taskId ?? ''; syncDeepApplyControls(); return; }
    const id = event.target.value;
    if (!deep.list?.jobs.some(job => job.taskId === id)) return;
    deep.taskId = id;
    deep.retry = null;
    deep.detail = null;
    setDeepNotice('');
    renderDeepDetail();
    send('deepDetail', { taskId: id, identityGeneration: deep.generation });
};
$('deepCreate').onclick = () => {
    const list = deep.list;
    const course = currentDeepCourse();
    if (!canSelectDeepCandidates(course)) return;
    const draft = deepCandidateDraft(course.id);
    const selected = course.candidates.filter(item => draft.selected.has(item.key));
    if (!selected.length || selected.length > list.maxItems) return;
    const attachAll = draft.mode === 'content';
    if (attachAll && draft.consent !== deepBatchKey(course, draft)) return;
    resetDeepConsent(draft);
    syncDeepCandidateControls(course.id);
    setDeepNotice('');
    send('deepCreate', { identityGeneration: deep.generation, reviewId: list.reviewId, revision: list.revision, course: course.id,
        reviewMode: draft.mode, attachAll, selectedKeys: selected.map(item => item.key),
        attachmentKeys: selected.filter(item => attachAll || (item.canRequestAttachment && draft.attachments.has(item.key))).map(item => item.key) });
};
for (const [id, action] of [['deepCopyPrompt', 'deepCopy'], ['deepOpenDirectory', 'deepOpenDirectory'],
    ['deepImport', 'deepImport'], ['deepCancel', 'deepCancel']])
    $(id).onclick = () => sendDeepAction(action);
$('deepClose').onclick = () => sendDeepAction('deepClose', { verifiedUncertain: currentDeepDetail()?.phase === 'Uncertain' });
$('deepArchive').onclick = () => sendDeepAction('deepArchive', { journalVersion: currentDeepDetail()?.journalVersion });

// Never retain another account's history or let an older page replace a newer request.
let historyRequest = 0, historyPage = 0, historyRows = [];
function resetDeepHistory() {
    ++historyRequest;
    historyPage = 0;
    $('deepHistory').open = false;
    paintDeepHistory([], '', 0);
}

function paintDeepHistory(rows, status, last) {
    historyRows = rows;
    const select = $('deepHistorySelect');
    setOptions(select, rows.map(job => [job.taskId, L('deep.historyItem', job.date,
        L('deep.taskLabel', job.course, deepPhase(job.phase), job.count, job.taskId.slice(0, 8)))]), select.value);
    select.hidden = $('deepRestore').hidden = !rows.length;
    $('deepHistoryPrev').hidden = $('deepHistoryNext').hidden = !last;
    $('deepHistoryPrev').disabled = historyPage <= 0;
    $('deepHistoryNext').disabled = historyPage >= last;
    setText($('deepHistoryStatus'), status);
}

function loadDeepHistory(page) {
    if (state.view !== 'deep' || !deep.list?.persistent || !$('deepHistory').open) return;
    paintDeepHistory([], L('deep.loading'), 0);
    const error = send('deepHistory', { requestId: ++historyRequest, identityGeneration: deep.generation, page });
    if (error) paintDeepHistory([], error, 0);
}

function receiveDeepHistory(data) {
    if (state.view !== 'deep' || !acceptDeepMessage(data) || data.requestId !== historyRequest || !$('deepHistory').open) return;
    historyPage = data.page;
    paintDeepHistory(data.rows, !data.available ? L('deep.historyReadFailed') : !data.rows.length ? L('deep.noHistory') :
        L('deep.historyPage', data.page + 1, data.last + 1), data.last);
}

$('deepHistory').ontoggle = () => loadDeepHistory(historyPage);
$('deepHistoryRefresh').onclick = () => loadDeepHistory(historyPage);
$('deepHistoryPrev').onclick = () => loadDeepHistory(historyPage - 1);
$('deepHistoryNext').onclick = () => loadDeepHistory(historyPage + 1);
$('deepRestore').onclick = () => {
    const row = historyRows.find(entry => entry.taskId === $('deepHistorySelect').value);
    if (state.view === 'deep' && row && deep.list?.persistent && $('deepHistory').open)
        send('deepRestore', { identityGeneration: deep.generation, taskId: row.taskId, journalVersion: row.journalVersion });
};
$('deepReviewSelectAll').onchange = event => changeDeepReviewSelection(event.target.checked);
$('deepClearReviewSelection').onclick = () => changeDeepReviewSelection(false);
$('deepExpandEvidence').onclick = () => toggleDeepReviewEvidence(true);
$('deepCollapseEvidence').onclick = () => toggleDeepReviewEvidence(false);
$('deepApply').onclick = submitDeepApply;
$('reviewDeepMarkAction').onclick = () => {
    const menu = reviewMenu;
    const file = menu?.reviewId === state.review?.id ? state.review?.files.get(menu?.fileId) : null;
    closeReviewMenu(true);
    if (file?.deepEligible && file.key === menu.key) openDeepMark(file);
};
$('deepMarkCancel').onclick = () => $('deepMarkDialog').close();
$('deepRemoveMark').onclick = () => submitDeepMark(true);
$('deepMarkDialog').onclose = () => { deep.mark = null; $('deepMarkNote').value = ''; setText($('deepMarkFile'), ''); };
$('deepMarkForm').onsubmit = event => { event.preventDefault(); submitDeepMark(false); };
