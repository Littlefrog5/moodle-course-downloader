'use strict';

bindFirstRun();
renderDownload();
if (bridge) {
    bridge.addEventListener('message', receiveMessage);
    send('ready');
} else document.documentElement.dataset.languageReady = '';
