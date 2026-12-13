'use strict';

let editingAccount;
function openAccountDialog(account) {
    editingAccount = account;
    setText($('accountDialogTitle'), account ? L('account.edit') : L('account.add'));
    $('username').value = account?.username || '';
    $('password').value = '';
    $('password').required = !account;
    setText($('passwordHint'), account ? L('account.editPasswordHint') : L('account.newPasswordHint'));
    $('accountDialog').showModal();
    $('username').focus();
}

let deletingAccount;
function showDeleteDialog(account) {
    deletingAccount = account;
    setText($('deleteDescription'), L('account.deleteDescription', account.username));
    $('deleteDialog').returnValue = 'cancel';
    $('deleteDialog').showModal();
}

function renderSettings(data) {
    const target = $('accountsList');
    const accounts = document.createDocumentFragment();
    for (const account of data.accounts) {
        const row = element('div', 'account-entry');
        row.dataset.account = account.id;
        const identity = element('div', 'account-identity');
        identity.append(element('strong', '', account.username));
        if (account.isDefault) identity.append(element('span', 'pill', L('account.default')));
        const actions = element('div', 'actions');
        actions.append(button(L('common.edit'), () => openAccountDialog(account), 'account-edit'));
        if (!account.isDefault) actions.append(button(L('account.makeDefault'), () => send('accountDefault', account), 'account-default'));
        actions.append(button(L('common.delete'), () => showDeleteDialog(account), 'account-delete'));
        if (account.isDefault)
            actions.append(button(L('account.disableAutoLogin'), () => send('accountPause'), 'account-pause', 'accountPause'));
        row.append(identity, actions);
        accounts.append(row);
    }
    target.replaceChildren(accounts);
    const storageUnavailable = ['Invalid', 'Unavailable'].includes(data.storage);
    $('accountAdd').disabled = storageUnavailable;
    setText($('accountNotice'), data.message || (storageUnavailable ? L('account.storageUnavailable') : ''));
    $('accountNotice').hidden = !$('accountNotice').textContent;
    setOptions($('preferenceTerm'), [['', L('settings.chooseTerm')], ...data.terms.map(term => [term, term])], data.semester || '');
    $('preferenceMode').value = data.modes;
    $('libraryContentPreference').checked = Boolean(data.checkLikelyExistingFiles);
    for (const id of ['agentHarness', 'agentCopyConfig', 'agentCopyForAi']) $(id).disabled = !data.agentAvailable;
    $('agentUnavailable').hidden = Boolean(data.agentAvailable);
    renderPreviewApplications(data.previewApplications || [], data.previewMessage);
    updatePreferenceFields();
}

function renderPreviewApplications(applications, message) {
    const target = $('previewApplications');
    const activeId = target.contains(document.activeElement) ? document.activeElement.id : '';
    const rows = document.createDocumentFragment();
    for (const app of applications) {
        const row = element('div', 'preview-application-row');
        const select = element('select');
        select.id = `preview-mode-${app.kind}`;
        const label = element('label', 'preview-application-label', app.label);
        label.htmlFor = select.id;
        const modes = [['SystemDefault', L('preview.windowsDefault')], ['Custom', L('preview.customApp')]];
        if (app.canUseBuiltIn) modes.unshift(['BuiltIn', L('preview.builtIn')]);
        setOptions(select, modes, app.mode);
        const save = button('', () => {
            const mode = select.value;
            for (const control of target.querySelectorAll('select, button')) control.disabled = true;
            send('savePreviewApplication', { kind: app.kind, mode });
        }, '', `preview-save-${app.kind}`);
        const sync = () => {
            setText(save, select.value === 'Custom' ? app.application ? L('preview.changeApp') : L('preview.chooseApp') : L('common.save'));
            save.disabled = select.value !== 'Custom' && select.value === app.mode;
        };
        select.addEventListener('change', sync);
        sync();
        const controls = element('div', 'settings-option-group');
        controls.append(select, save);
        row.append(label, controls);
        if (app.mode === 'Custom') row.append(element('small', '', app.application || L('preview.appMissing')));
        rows.append(row);
    }
    target.replaceChildren(rows);
    if (activeId) ($(activeId)?.disabled ? $(activeId.replace('-save-', '-mode-')) : $(activeId))?.focus({ preventScroll: true });
    setText($('previewSettingsNotice'), message || '');
    $('previewSettingsNotice').hidden = !message;
}

function updatePreferenceFields() {
    const fixed = $('preferenceMode').value === 'FixedSemester';
    $('preferenceTermField').hidden = !fixed;
    $('savePreferences').disabled = fixed && !$('preferenceTerm').value;
}


$('navSettings').onclick = () => { show('settings'); send('settings'); };
$('interfaceLanguage').onchange = event => {
    const field = event.currentTarget;
    field.setAttribute('aria-busy', 'true');
    if (send('saveLanguage', { language: field.value, requestId: ++languageRequest })) {
        field.value = uiLanguage;
        field.removeAttribute('aria-busy');
    }
};

$('accountAdd').onclick = () => openAccountDialog(null);
$('cancelAccount').onclick = () => $('accountDialog').close();
$('accountDialog').addEventListener('close', () => { $('password').value = ''; editingAccount = null; });
$('accountForm').addEventListener('submit', event => {
    event.preventDefault();
    send(editingAccount ? 'accountEdit' : 'accountAdd', {
        id: editingAccount?.id, revision: editingAccount?.revision, username: $('username').value, password: $('password').value
    });
    $('password').value = '';
    $('accountDialog').close();
});
$('deleteDialog').addEventListener('close', () => {
    if (deletingAccount && $('deleteDialog').returnValue === 'delete') send('accountDelete', deletingAccount);
    deletingAccount = null;
});
$('preferenceMode').onchange = $('preferenceTerm').onchange = updatePreferenceFields;
$('libraryContentPreference').onchange = e => send('libraryContentPreference', { enabled: e.target.checked });
$('agentCopyConfig').onclick = () => send('agentCopyConfig', { harness: $('agentHarness').value });
$('agentCopyForAi').onclick = () => send('agentCopyForAi');
$('packLogs').onclick = () => {
    $('packLogs').disabled = true;
    $('packLogs').setAttribute('aria-busy', 'true');
    if (send('exportLogs')) handlers.logExportFinished({});
};
$('preferencesForm').addEventListener('submit', event => {
    event.preventDefault();
    send('savePreferences', { mode: $('preferenceMode').value, semester: $('preferenceTerm').value });
});
