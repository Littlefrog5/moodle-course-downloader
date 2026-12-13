'use strict';

const firstRunPanels = { account: 'firstRunAccount', agent: 'firstRunAgent', location: 'firstRunLocation' };
const firstRun = {
    visible: false, step: 'account', agentAvailable: false,
    editing: null, saving: false, checking: false, saveError: null, courseList: null
};

function firstRunStatus(id, text, kind = '') {
    const node = $(id);
    node.hidden = !text;
    node.dataset.kind = kind;
    setText(node, text || '');
}

function clearFirstRunPassword() {
    $('firstRunPassword').value = '';
    if (firstRun.editing) $('firstRunUsername').value = '';
    firstRun.editing = null;
}

function cancelFirstRunNavigation() {
    if (state.organizerRequest?.locationSetup) state.organizerRequest.navigate = false;
}

function receiveFirstRun(data) {
    const hadFocus = $('firstRun').contains(document.activeElement);
    if (!data.visible || data.step !== firstRun.step) {
        clearFirstRunPassword();
        cancelFirstRunNavigation();
    }
    Object.assign(firstRun, data);
    if (data.openHome) show('courses');
    updateCoursesSurface();
    if (!data.focus || state.view !== 'courses') return;
    if (data.visible) $(`${firstRunPanels[data.step]}Heading`).focus();
    else if (hadFocus) $('coursesHeading').focus();
}

function firstRunAccountSaved(data) {
    firstRun.saving = false;
    firstRun.checking = data.saved;
    firstRun.saveError = data.saved ? null : data.message || L('account.saveFailed');
    if (data.saved) {
        const hadFocus = $('firstRunAccountForm').contains(document.activeElement) || document.activeElement === document.body;
        clearFirstRunPassword();
        if (firstRun.visible && firstRun.step === 'account' && state.view === 'courses' && hadFocus)
            $('firstRunAccountHeading').focus({ preventScroll: true });
    } else if (firstRun.editing && state.session.savedProfile?.revision !== firstRun.editing.revision) {
        clearFirstRunPassword();
    }
    renderFirstRun();
}

function firstRunSessionChanged(data) {
    if (data.status !== 'loading') firstRun.checking = false;
    if (!firstRun.saving && firstRun.editing && data.savedProfile?.revision !== firstRun.editing.revision)
        clearFirstRunPassword();
}

function renderFirstRun() {
    $('firstRun').hidden = !firstRun.visible;
    if (!firstRun.visible || state.view !== 'courses') return;
    const { step, agentAvailable } = firstRun;
    const session = state.session;
    const signedIn = session.hasSession && (session.status === 'ready' || session.status === 'empty');
    for (const [name, panel] of Object.entries(firstRunPanels)) $(panel).hidden = name !== step;
    for (const marker of $('firstRun').querySelectorAll('[data-step]')) {
        if (marker.dataset.step === step) marker.setAttribute('aria-current', 'step');
        else marker.removeAttribute('aria-current');
    }
    $('firstRunBack').hidden = step === 'account';
    $('firstRunNext').hidden = step === 'location';
    $('firstRunFinish').hidden = step !== 'location';
    $('firstRunFinish').classList.toggle('primary', step === 'location' && !(signedIn && state.courses.length));
    setText($('firstRunNext'), step === 'account' && !signedIn ? L('firstRun.withoutLogin') :
        step === 'agent' && !agentClients.length ? L('firstRun.skipAgent') : L('firstRun.next'));

    if (step === 'account') renderFirstRunAccount(signedIn);
    if (step === 'agent') {
        for (const id of ['firstRunAgentHarness', 'firstRunCopyConfig', 'firstRunCopyForAi'])
            $(id).disabled = !agentAvailable;
        firstRunStatus('firstRunAgentUnavailable', !agentAvailable ? L('agent.unavailable') : null, 'warning');
    }
    if (step === 'location') {
        if (firstRun.courseList !== state.courses) {
            const select = $('firstRunCourse');
            const chosen = select.value;
            select.replaceChildren(courseSwitchOptions());
            select.value = state.courses.some(course => String(course.id) === chosen) ? chosen : '';
            firstRun.courseList = state.courses;
        }
        const available = signedIn && state.courses.length > 0;
        $('firstRunLocationFields').hidden = !available;
        $('firstRunOpenLocations').disabled = !available || !$('firstRunCourse').value || organizerSwitchBusy() || Boolean(state.review?.scanning);
        $('firstRunCourse').disabled = Boolean(state.organizerRequest?.locationSetup);
        firstRunStatus('firstRunLocationStatus', available ? null : L(signedIn ? 'firstRun.locationEmpty' : 'firstRun.locationUnavailable'));
    }
}

function renderFirstRunAccount(signedIn) {
    const session = state.session;
    const busy = firstRun.saving || firstRun.checking || session.status === 'loading' || working() || Boolean(state.review?.scanning || state.review?.zipBusy);
    const profile = session.savedProfile;
    const canCreate = !profile && !session.hasSavedAccounts && !signedIn && (session.status !== 'loading' || firstRun.saving);
    $('firstRunAccountForm').hidden = !(firstRun.editing || canCreate);
    $('firstRunUsername').readOnly = Boolean(firstRun.editing);
    $('firstRunCancelPassword').hidden = !firstRun.editing;
    $('firstRunRetryLogin').hidden = !profile || signedIn || Boolean(firstRun.editing);
    $('firstRunChangePassword').hidden = !profile || Boolean(firstRun.editing);
    $('firstRunManageAccounts').hidden = Boolean(profile) || !session.hasSavedAccounts || signedIn;
    $('firstRunManualLogin').hidden = signedIn;
    for (const id of ['firstRunUsername', 'firstRunPassword', 'firstRunSaveAccount', 'firstRunCancelPassword', 'firstRunRetryLogin', 'firstRunChangePassword', 'firstRunManualLogin'])
        $(id).disabled = busy;
    $('firstRunAccountForm').setAttribute('aria-busy', String(firstRun.saving));
    setText($('firstRunPasswordLabel'), L(firstRun.editing ? 'firstRun.newPassword' : 'account.password'));
    const text = firstRun.saving ? L('firstRun.accountSaving') : firstRun.saveError ?
        (firstRun.saveError.key === 'account.saveFailed' ? firstRun.saveError : L('firstRun.accountSaveFailed', firstRun.saveError)) :
        busy && (profile || firstRun.checking || session.status === 'loading') ? L('firstRun.accountChecking') :
        signedIn ? L('firstRun.accountVerified') : profile ? L('firstRun.accountUnverified', profile.username) : null;
    firstRunStatus('firstRunAccountStatus', text, firstRun.saveError ? 'warning' : signedIn && !busy ? 'success' : '');
}

function bindFirstRun() {
    for (const [id, action] of Object.entries({ openFirstRun: 'firstRunOpen', firstRunCollapse: 'firstRunCollapse',
        firstRunSkip: 'firstRunSkip', firstRunBack: 'firstRunBack', firstRunNext: 'firstRunNext', firstRunFinish: 'firstRunFinish' })) {
        $(id).onclick = () => {
            if (action !== 'firstRunOpen') {
                cancelFirstRunNavigation();
                $('firstRunPassword').value = '';
            }
            send(action);
        };
    }
    $('firstRunAccountForm').addEventListener('submit', event => {
        event.preventDefault();
        if ($('firstRunSaveAccount').disabled) return;
        const error = send('firstRunSaveAccount', { id: firstRun.editing?.id, revision: firstRun.editing?.revision,
            username: $('firstRunUsername').value, password: $('firstRunPassword').value });
        $('firstRunPassword').value = '';
        if (error) { firstRunAccountSaved({ saved: false, message: error }); return; }
        firstRun.saving = true;
        firstRun.saveError = null;
        renderFirstRun();
    });
    $('firstRunChangePassword').onclick = () => {
        firstRun.editing = state.session.savedProfile;
        if (!firstRun.editing) return;
        firstRun.saveError = null;
        $('firstRunUsername').value = firstRun.editing.username;
        renderFirstRun();
        $('firstRunPassword').focus();
    };
    $('firstRunCancelPassword').onclick = () => {
        clearFirstRunPassword();
        firstRun.saveError = null;
        renderFirstRun();
        $('firstRunChangePassword').focus();
    };
    $('firstRunRetryLogin').onclick = () => { firstRun.saveError = null; send('firstRunRetryLogin'); };
    $('firstRunManualLogin').onclick = () => { firstRun.saveError = null; renderFirstRun(); $('login').click(); };
    $('firstRunManageAccounts').onclick = () => $('navSettings').click();
    $('firstRunAgentHarness').replaceChildren(...Array.from($('agentHarness').options, node => node.cloneNode(true)));
    $('firstRunCopyConfig').onclick = () => send('agentCopyConfig', { harness: $('firstRunAgentHarness').value });
    $('firstRunCopyForAi').onclick = () => send('agentCopyForAi', { firstRun: true });
    $('firstRunCourse').onchange = renderFirstRun;
    $('firstRunOpenLocations').onclick = () => {
        const course = Number($('firstRunCourse').value);
        if (course > 0) openReview({ scope: 'course', course }, 'firstRunLocations');
    };
}
