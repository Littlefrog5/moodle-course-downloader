'use strict';

const $ = id => document.getElementById(id);

// Bind copy to existing nodes so a language switch cannot reset state, scroll, focus or downloads.
const copies = new WeakMap();
const copyAttributes = ['aria-label', 'title', 'label', 'placeholder'];
let uiLanguage = 'zh-Hans';
let uiCatalog = Object.create(null);
let languageRequest = 0;
let agentClients = [];

function L(key, ...args) { return { key, args }; }
function isCopy(value) { return value && typeof value.key === 'string' && Array.isArray(value.args); }
function localized(value) {
    if (!isCopy(value)) return String(value ?? '');
    const pair = Object.hasOwn(uiCatalog, value.key) ? uiCatalog[value.key] : null;
    return (pair?.[uiLanguage === 'en' ? 1 : 0] ?? value.key)
        .replace(/\{(\d+)\}/g, (_, index) => localized(value.args[Number(index)]));
}

function paintCopy(node, field, value) {
    const text = localized(value);
    if (field === 'text') {
        if (node.textContent !== text) node.textContent = text;
    } else if (node.getAttribute(field) !== text) node.setAttribute(field, text);
}

function setCopy(node, field, value) {
    if (node.nodeType === Node.ELEMENT_NODE) node.removeAttribute(field === 'text' ? 'data-i18n' : 'data-i18n-' + field);
    if (isCopy(value)) {
        if (!copies.has(node)) copies.set(node, new Map());
        copies.get(node).set(field, value);
    } else copies.get(node)?.delete(field);
    paintCopy(node, field, value);
}

function setText(node, value) { setCopy(node, 'text', value); }
function getTextCopy(node) { return node && (copies.get(node)?.get('text') ?? node.textContent); }
function copyNode(value) {
    const text = document.createTextNode('');
    setText(text, value);
    return text;
}

function applyLanguage(data) {
    if (data.requestId != null && data.requestId !== languageRequest) return;
    if (data.catalog) uiCatalog = data.catalog;
    uiLanguage = data.language === 'en' ? 'en' : 'zh-Hans';
    const root = document.documentElement;
    root.lang = uiLanguage;
    for (const nav of document.querySelectorAll('.nav-button'))
        nav.title = localized(L(nav.querySelector('span').dataset.i18n));
    const tree = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT);
    for (let node = tree.currentNode; node; node = tree.nextNode()) {
        if (node.nodeType === Node.ELEMENT_NODE) {
            if (node.dataset.i18n) paintCopy(node, 'text', L(node.dataset.i18n));
            for (const attr of copyAttributes) {
                const key = node.getAttribute('data-i18n-' + attr);
                if (key) paintCopy(node, attr, L(key));
            }
        }
        for (const [field, copy] of copies.get(node) || []) paintCopy(node, field, copy);
    }
    const field = $('interfaceLanguage');
    field.value = uiLanguage;
    field.removeAttribute('aria-busy');
    setText($('languageNotice'), data.message || '');
    $('languageNotice').hidden = !data.message;
    renderAgentConnections();
    paintDeepPrompt();
    const initial = !root.hasAttribute('data-language-ready');
    root.dataset.languageReady = '';
    if (initial) send('rendered');
}

function renderAgentConnections() {
    const status = $('agentConnectionStatus');
    const connected = agentClients.length > 0;
    const names = agentClients.join(uiLanguage === 'en' ? ', ' : '、');
    const nameField = $('agentConnectionNames');
    setText(nameField, names);
    nameField.hidden = !connected;
    setText($('agentConnectionLabel'), connected ? L('agent.statusConnected', '') : L('agent.statusDisconnected'));
    status.toggleAttribute('data-connected', connected);
}


function element(tag, classes, text) {
    const node = document.createElement(tag);
    if (classes) node.className = classes;
    if (text !== undefined) setText(node, text);
    return node;
}

function button(text, onClick, classes = '', id = '') {
    const node = element('button', classes, text);
    if (id) node.id = id;
    node.type = 'button';
    node.addEventListener('click', onClick);
    return node;
}

function option(value, label) {
    const node = element('option', '', label);
    node.value = value;
    return node;
}

function setOptions(select, items, chosen) {
    select.replaceChildren(...items.map(([value, label]) => option(value, label)));
    if (items.some(([value]) => value === chosen)) select.value = chosen;
}


let toastTimer;
function toast(message, persistent = false) {
    clearTimeout(toastTimer);
    setText($('toast'), message);
    $('toast').hidden = !message;
    if (message && !persistent) toastTimer = setTimeout(() => { $('toast').hidden = true; }, 2800);
}

let catalogNoticeTimer;
function showCatalogNotice(data) {
    if (data && state.catalogNotice?.folder && !data.folder) return;
    clearTimeout(catalogNoticeTimer);
    state.catalogNotice = data;
    $('catalogNotice').hidden = !data;
    setText($('catalogNoticeText'), data?.message || '');
    $('catalogNoticeOpen').hidden = !data?.folder;
    if (data && !data.folder) catalogNoticeTimer = setTimeout(() => showCatalogNotice(null), 4000);
}
