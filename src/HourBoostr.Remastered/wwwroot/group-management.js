"use strict";

window.HBRGroupManagement = (() => {
  const card = `<section class="panel form-panel" id="group-memberships" aria-labelledby="group-memberships-title">
    <div class="panel-title"><div><h2 id="group-memberships-title">Joined groups</h2>
    <p>Select memberships to leave for this Steam account.</p></div>
    <button type="button" class="button" data-membership-refresh>Refresh</button></div>
    <p class="hint" data-membership-status role="status">Loading Steam memberships…</p>
    <div class="button-row">
      <button type="button" class="button" data-membership-select disabled>Select all</button>
      <button type="button" class="button" data-tone="danger" data-membership-leave disabled>Leave selected</button>
    </div>
    <div class="membership-lists" data-membership-lists></div>
    <div data-membership-result aria-live="polite"></div>
  </section>`;

  function mount(section, accountId, accountName) {
    const path = `/api/accounts/${encodeURIComponent(accountId)}/groups`;
    const refresh = $("[data-membership-refresh]", section);
    const selectAll = $("[data-membership-select]", section);
    const leave = $("[data-membership-leave]", section);
    const status = $("[data-membership-status]", section);
    const lists = $("[data-membership-lists]", section);
    const result = $("[data-membership-result]", section);
    const selected = new Set();
    const key = (group) => `${group.kind}:${group.id}`;
    let groups = [], job = null, busy = false, loaded = false, pollTimer;

    function update() {
      const locked = busy || job?.running;
      refresh.disabled = Boolean(locked);
      selectAll.disabled = leave.disabled = true;
      if (loaded && !locked) {
        selectAll.disabled = !groups.length;
        leave.disabled = !selected.size;
      }
      selectAll.textContent = groups.length && selected.size === groups.length ? "Clear selection" : "Select all";
      leave.textContent = selected.size ? `Leave selected (${selected.size})` : "Leave selected";
      $$("input", lists).forEach(input => {
        input.checked = selected.has(input.value);
        input.disabled = Boolean(locked) || !loaded;
      });
      if (loaded) status.textContent = `${groups.length} joined · ${selected.size} selected`;
    }

    function renderLists() {
      const options = (kind, label, empty) => {
        const members = groups.filter(group => group.kind === kind);
        return `<fieldset class="membership-list">
          <legend>${label} (${members.length})</legend>
          <div class="membership-options">${members.map(group =>
            `<label class="check-label membership-option"><input type="checkbox" value="${escapeHtml(key(group))}">
              <span>${escapeHtml(group.name || group.id)}</span>${group.readOnly ? '<span class="membership-badge">Read-only</span>' : ""}</label>`
          ).join("") || `<p class="hint">${empty}</p>`}</div></fieldset>`;
      };
      lists.innerHTML = options("chat", "Group chats", "No joined group chats.") +
        options("community", "Steam Community groups", "No joined Community groups.");
    }

    function showJob() {
      if (!job) return;
      const left = job.results.filter(item => item.status === "left").length;
      const issues = job.results.filter(item => item.status === "failed" || item.status === "unconfirmed");
      const noLongerJoined = job.results.filter(item => item.status === "not_joined").length;
      if (job.running) {
        result.innerHTML = `<p class="callout">Leaving groups… ${job.results.length} of ${job.total} checked. ${left} left.</p>`;
        return;
      }
      result.innerHTML = `<p class="callout">${left} left · ${noLongerJoined} already gone · ${issues.length} unconfirmed${job.total > job.results.length ? ` · ${job.total - job.results.length} remaining` : ""}</p>` +
        (job.error ? `<p class="error">${escapeHtml(job.error)}</p>` : "") +
        (issues.length ? `<details><summary>Groups to check in Steam</summary><ul>${issues.map(item =>
          `<li>${escapeHtml(item.name || item.id)} · ${item.kind === "chat" ? "Group chat" : "Community group"}</li>`
        ).join("")}</ul></details>` : "");
    }

    async function load() {
      if (busy || !section.isConnected) return;
      busy = true;
      update();
      status.textContent = "Loading Steam memberships…";
      try {
        const data = await api(path);
        if (!section.isConnected) return;
        groups = data.groups;
        job = data.job;
        const available = new Set(groups.map(key));
        for (const id of selected) if (!available.has(id)) selected.delete(id);
        loaded = true;
        renderLists();
        showJob();
        if (job?.running) queueStatus();
      } catch (error) {
        loaded = false;
        status.textContent = error.message;
      } finally {
        busy = false;
        update();
      }
    }

    function queueStatus() {
      clearTimeout(pollTimer);
      pollTimer = setTimeout(async () => {
        if (!section.isConnected) return;
        try {
          const { job: latest } = await api(path + "?statusOnly=true");
          if (!latest && job?.running) {
            result.textContent = "Group leave status was reset. Check your current Steam memberships.";
          }
          job = latest;
          showJob();
          update();
          if (job?.running) queueStatus();
          else { selected.clear(); await load(); }
        } catch (error) {
          result.textContent = "Group leave status is temporarily unavailable. Checking again…";
          queueStatus();
        }
      }, 1600);
    }

    lists.addEventListener("change", (event) => {
      const input = event.target;
      if (input.type !== "checkbox") return;
      if (input.checked) selected.add(input.value);
      else selected.delete(input.value);
      update();
    });
    refresh.addEventListener("click", load);
    selectAll.addEventListener("click", () => {
      if (selected.size === groups.length) selected.clear();
      else groups.forEach(group => selected.add(key(group)));
      update();
    });
    leave.addEventListener("click", () => {
      const choices = groups.filter(group => selected.has(key(group)));
      const chats = choices.filter(group => group.kind === "chat").length;
      const requestId = crypto.randomUUID();
      dialog(`Leave ${choices.length} selected ${choices.length === 1 ? "group" : "groups"}?`,
        `<form><p><strong>${escapeHtml(accountName)}</strong> will leave ${chats} group chats and ${choices.length - chats} Community groups. You may need new invitations to rejoin.</p>
          <details><summary>Review selected memberships</summary><ul class="membership-confirmation">${choices.map(group =>
            `<li>${escapeHtml(group.name || group.id)} · ${group.kind === "chat" ? "Group chat" : "Community group"}</li>`).join("")}</ul></details>
          <p class="error" id="dialog-error" role="alert"></p>
          <div class="button-row"><button type="button" class="button" data-action="close-dialog" autofocus>Cancel</button>
          <button class="button" data-tone="danger" type="submit">Leave selected groups</button></div></form>`,
        async () => {
          if (!section.isConnected || ui.selected !== accountId) throw new Error("The selected Steam account changed. Open Groups again.");
          job = await api(path, "POST", { requestId, groups: choices.map(({ kind, id }) => ({ kind, id })) });
          closeDialog();
          showJob();
          update();
          queueStatus();
        });
    });
    void load();
  }

  return { card, mount };
})();
