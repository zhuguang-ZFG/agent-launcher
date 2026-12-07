const { ipcRenderer } = require('electron');

window.addEventListener('DOMContentLoaded', async () => {
    const reply = await ipcRenderer.invoke('chipdeck:f03:echo', '芯舟-π');
    ipcRenderer.send('chipdeck:f03:result', reply);
}, { once: true });
