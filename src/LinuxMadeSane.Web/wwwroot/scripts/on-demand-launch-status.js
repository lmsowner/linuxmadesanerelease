/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

(() => {
  const root = document.getElementById('launch');
  const log = document.getElementById('log');
  const summary = document.getElementById('summary');
  const spinner = document.querySelector('.hero-spinner');
  const actions = document.getElementById('actions');
  document.getElementById('close').addEventListener('click', () => window.close());
  let finished = false;

  const stopWithError = message => {
    finished = true;
    spinner.style.display = 'none';
    summary.textContent = message;
    actions.classList.add('show');
  };

  const render = data => {
    log.replaceChildren();
    const entries = Array.isArray(data.entries) ? data.entries : [];
    entries.forEach((entry, index) => {
      const item = document.createElement('li');
      const isCurrent = data.state === 'running' && index === entries.length - 1;
      item.className = data.state === 'failed' && index === entries.length - 1 ? 'failed' : (isCurrent ? 'current' : 'done');
      const icon = document.createElement('span');
      icon.className = 'icon';
      if (isCurrent) {
        icon.className = 'step-spinner';
      } else {
        icon.textContent = item.className === 'failed' ? '×' : '✓';
      }
      const message = document.createElement('span');
      message.className = 'message';
      message.textContent = entry.message;
      const time = document.createElement('time');
      time.className = 'time';
      time.textContent = new Date(entry.timestampUtc).toLocaleTimeString([], {hour:'2-digit',minute:'2-digit',second:'2-digit'});
      item.append(icon, message, time);
      log.append(item);
    });
  };

  const poll = async () => {
    if (finished) return;
    try {
      const response = await fetch(root.dataset.statusUrl, {credentials:'same-origin',cache:'no-store'});
      if (response.status === 401 || response.status === 403) {
        stopWithError('Your LMS sign-in ended before the app connection was ready. Return to LMS and sign in again.');
        return;
      }
      if (response.status === 404) {
        stopWithError('This app launch is no longer available. Return to On-Demand Apps and open it again.');
        return;
      }
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      const data = await response.json();
      render(data);
      if (data.state === 'succeeded') {
        finished = true;
        summary.textContent = 'Connection ready. Passing your LMS sign-in to the app.';
        setTimeout(() => window.location.replace(data.completionUrl), 350);
        return;
      }
      if (data.state === 'failed') {
        stopWithError(data.error || 'The app connection could not be created.');
        return;
      }
      summary.textContent = entriesSummary(data.entries);
    } catch {
      summary.textContent = 'Reconnecting to LMS while the app preparation continues…';
    }
    setTimeout(poll, 600);
  };

  const entriesSummary = entries => Array.isArray(entries) && entries.length
    ? entries[entries.length - 1].message
    : 'LMS is preparing a secure temporary connection.';
  poll();
})();
