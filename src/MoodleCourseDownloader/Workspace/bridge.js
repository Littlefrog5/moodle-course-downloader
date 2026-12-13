'use strict';

const bridge = window.chrome?.webview;
const bridgeVersion = 1;
let contract = null;

function acceptContract(description) {
    if (description?.version !== bridgeVersion || !Number.isSafeInteger(description.maxChars) || description.maxChars <= 0 ||
        !Array.isArray(description.actions) || !Array.isArray(description.events)) return false;
    const events = new Set(description.events);
    if (events.size !== Object.keys(handlers).length || !Object.keys(handlers).every(name => events.has(name))) return false;
    contract = { actions: new Set(description.actions), maxChars: description.maxChars };
    return true;
}

function receiveMessage({ data: envelope }) {
    if (envelope?.version !== bridgeVersion || typeof envelope.type !== 'string' || !Object.hasOwn(handlers, envelope.type)) return;
    const { type, data } = envelope;
    if (!contract && (type !== 'language' || !acceptContract(data?.protocol))) return; // Native startup timeout is still armed.
    if (type === 'catalogOverrides' ? !Array.isArray(data) : type !== 'downloadCancelling' &&
        (!data || typeof data !== 'object' || Array.isArray(data))) return;
    handlers[type](data);
}

function send(action, data = {}) {
    const message = { ...data, action, version: bridgeVersion };
    let error;
    try {
        if (action !== 'ready' && !contract?.actions.has(action)) error = L('common.operationFailed');
        else if (contract && JSON.stringify(message).length > contract.maxChars) error = L('common.messageTooLarge');
        else { bridge.postMessage(message); return null; }
    } catch { error = L('common.operationFailed'); }
    if (action !== 'downloadAvailability') toast(error);
    return error;
}
