'use strict';

const message = document.getElementById('message');
const statusList = document.getElementById('status');
const auditBody = document.getElementById('audit');
const authenticationForm = document.getElementById('authentication-form');
const bannerForm = document.getElementById('banner-form');
const adminGroupsInput = document.getElementById('admin-groups');
const bannerMessageInput = document.getElementById('banner-message');
const adminConsole = document.getElementById('admin-console');
const logoutButton = document.getElementById('logout-button');
const validateAdButton = document.getElementById('validate-ad-button');
const adTrustSummary = document.getElementById('ad-trust-summary');
const adTrustGroups = document.getElementById('ad-trust-groups');
const ldapForm = document.getElementById('ldap-form');
const testLdapButton = document.getElementById('test-ldap-button');
const ldapResult = document.getElementById('ldap-result');
const ldapEnabled = document.getElementById('ldap-enabled');
const ldapHost = document.getElementById('ldap-host');
const ldapPort = document.getElementById('ldap-port');
const ldapSsl = document.getElementById('ldap-ssl');
const ldapBaseDn = document.getElementById('ldap-base-dn');
const ldapBindUsername = document.getElementById('ldap-bind-username');
const ldapPassword = document.getElementById('ldap-password');
const ldapPasswordStatus = document.getElementById('ldap-password-status');
const localLoginSection = document.getElementById('local-login-section');
const localLoginForm = document.getElementById('local-login-form');
const windowsLoginButton = document.getElementById('windows-login-button');
const localUsernameInput = document.getElementById('local-username');
const localPasswordInput = document.getElementById('local-password');
const localAdminUsernameLabel = document.getElementById('local-admin-username');
const localAdminPasswordForm = document.getElementById('local-admin-password-form');
const newLocalPasswordInput = document.getElementById('new-local-password');
const confirmLocalPasswordInput = document.getElementById('confirm-local-password');

function addStatus(label, value, className = '') {
  const term = document.createElement('dt');
  term.textContent = label;
  const description = document.createElement('dd');
  description.textContent = String(value);
  description.className = className;
  statusList.append(term, description);
}

async function loadAdminConsole() {
  adminConsole.hidden = true;
  logoutButton.hidden = true;
  statusList.replaceChildren();
  auditBody.replaceChildren();
  try {
    // Use one protected request as the authentication gate. Starting several protected
    // requests in parallel can cause one Windows credential prompt per Negotiate challenge.
    const statusResponse = await fetch('/api/admin/status');
    if (statusResponse.status === 401) {
      localLoginSection.hidden = false;
      throw new Error('Sign in with the break-glass account to continue.');
    }
    if (statusResponse.status === 403) {
      localLoginSection.hidden = false;
      throw new Error('Your account is authenticated but is not in an authorized administrator group.');
    }
    if (!statusResponse.ok)
      throw new Error(`The server returned ${statusResponse.status}.`);

    const status = await statusResponse.json();
    const [auditResponse, bannerResponse, ldapResponse] = await Promise.all([
      fetch('/api/admin/audit?limit=100'),
      fetch('/api/banner'),
      fetch('/api/admin/ldap')
    ]);
    if (!auditResponse.ok || !ldapResponse.ok)
      throw new Error(`The server returned ${auditResponse.status}/${ldapResponse.status}.`);

    localLoginSection.hidden = true;
    adminConsole.hidden = false;
    logoutButton.hidden = false;
    const events = await auditResponse.json();
    if (bannerResponse.ok) {
      const banner = await bannerResponse.json();
      bannerMessageInput.value = banner.message ?? '';
    }
    if (ldapResponse.ok) {
      const ldap = await ldapResponse.json();
      ldapEnabled.checked = ldap.enabled;
      ldapHost.value = ldap.host;
      ldapPort.value = ldap.port;
      ldapSsl.checked = ldap.useSsl;
      ldapBaseDn.value = ldap.baseDn;
      ldapBindUsername.value = ldap.bindUsername;
      ldapPassword.value = '';
      ldapPasswordStatus.textContent = ldap.passwordStored
        ? 'A DPAPI-encrypted password is stored. Leave blank to retain it.'
        : 'No password is stored.';
    }
    localAdminUsernameLabel.textContent = status.localAdminUsername;
    addStatus('Server', status.server);
    addStatus('AD domain', status.domain);
    addStatus('Service identity', status.serviceIdentity);
    addStatus('Signed-in administrator', status.currentUser);
    addStatus('LibreOffice engine', status.libreOfficeAvailable ? 'Available' : 'Unavailable',
      status.libreOfficeAvailable ? 'ok' : 'warn');
    addStatus('Transport', status.https ? 'HTTPS' : 'HTTP — configure a certificate before network exposure',
      status.https ? 'ok' : 'warn');
    addStatus('Authorized AD groups', status.adminGroups.join(', '));
    addStatus('Converter access', 'Public');
    adminGroupsInput.value = status.adminGroups.join('\n');
    void validateAdTrust();

    for (const event of events) {
      const row = document.createElement('tr');
      for (const value of [
        new Date(event.timestamp).toLocaleString(),
        event.user,
        event.eventType,
        event.outcome,
        event.remoteAddress ?? '',
        event.requestId
      ]) {
        const cell = document.createElement('td');
        cell.textContent = value;
        row.appendChild(cell);
      }
      auditBody.appendChild(row);
    }

    message.textContent = status.currentUser === status.localAdminUsername
      ? 'Connected using the break-glass administrator account.'
      : 'Connected using Windows Integrated Authentication.';
    message.className = 'ok';
  } catch (error) {
    message.textContent = error.message;
    message.className = 'warn';
  }
}

function lines(value) {
  return value.split(/\r?\n/).map(item => item.trim()).filter(Boolean);
}

async function validateAdTrust() {
  validateAdButton.disabled = true;
  validateAdButton.textContent = 'Validating…';
  adTrustGroups.replaceChildren();
  try {
    const response = await fetch('/api/admin/ad-trust');
    if (!response.ok) throw new Error(`The server returned ${response.status}.`);
    const trust = await response.json();
    const ready = trust.allAdministratorGroupsResolved;
    adTrustSummary.textContent = ready
      ? `Windows trust is working for all administrator groups (${trust.domain}).`
      : `One or more administrator groups cannot be resolved through ${trust.domain}.`;
    adTrustSummary.className = `trust-summary ${ready ? 'ok' : 'warn'}`;
    for (const group of trust.groups) {
      const item = document.createElement('li');
      const title = document.createElement('strong');
      title.textContent = `${group.resolved ? '✓' : '!' } ${group.name} — ${group.purpose}`;
      const details = document.createElement('small');
      details.textContent = group.resolved
        ? `Resolved to ${group.securityIdentifier}${group.currentUserIsMember ? '; current user is a member' : ''}`
        : group.error;
      item.append(title, details);
      adTrustGroups.appendChild(item);
    }
  } catch (error) {
    adTrustSummary.textContent = `AD validation failed: ${error.message}`;
    adTrustSummary.className = 'trust-summary warn';
  } finally {
    validateAdButton.disabled = false;
    validateAdButton.textContent = 'Validate AD trust';
  }
}

validateAdButton.addEventListener('click', validateAdTrust);

function ldapPayload() {
  return {
    enabled: ldapEnabled.checked,
    host: ldapHost.value,
    port: Number(ldapPort.value),
    useSsl: ldapSsl.checked,
    baseDn: ldapBaseDn.value,
    bindUsername: ldapBindUsername.value,
    password: ldapPassword.value
  };
}

ldapSsl.addEventListener('change', () => {
  if (ldapPort.value === '389' || ldapPort.value === '636')
    ldapPort.value = ldapSsl.checked ? '636' : '389';
});

testLdapButton.addEventListener('click', async () => {
  if (!ldapForm.reportValidity()) return;
  testLdapButton.disabled = true;
  testLdapButton.textContent = 'Testing…';
  ldapResult.textContent = 'Connecting to the directory…';
  ldapResult.className = 'message';
  try {
    const response = await fetch('/api/admin/ldap/test', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(ldapPayload())
    });
    const result = await response.json().catch(() => null);
    if (!response.ok) throw new Error(result?.error ?? result?.detail ?? `The server returned ${response.status}.`);
    ldapResult.textContent = `Connected using ${result.authentication} over ${result.useSsl ? 'LDAPS' : 'LDAP'}.`;
    ldapResult.className = 'message ok';
  } catch (error) {
    ldapResult.textContent = `Connection failed: ${error.message}`;
    ldapResult.className = 'message warn';
  } finally {
    testLdapButton.disabled = false;
    testLdapButton.textContent = 'Test connection';
  }
});

ldapForm.addEventListener('submit', async event => {
  event.preventDefault();
  const submit = event.submitter;
  submit.disabled = true;
  try {
    const payload = ldapPayload();
    const response = await fetch('/api/admin/ldap', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    const body = await response.json().catch(() => null);
    if (!response.ok) {
      throw new Error(body?.detail ?? `The server returned ${response.status}.`);
    }
    ldapPassword.value = '';
    ldapPasswordStatus.textContent = body?.passwordStored
      ? 'A DPAPI-encrypted password is stored. Leave blank to retain it.'
      : 'No password is stored.';
    ldapResult.textContent = body?.passwordStored
      ? 'LDAP profile and encrypted credentials saved.'
      : 'LDAP profile saved without a bind password.';
    ldapResult.className = 'message ok';
  } catch (error) {
    ldapResult.textContent = `Save failed: ${error.message}`;
    ldapResult.className = 'message warn';
  } finally {
    submit.disabled = false;
  }
});

async function showMutationResult(response) {
  const body = await response.json().catch(() => null);
  if (!response.ok) {
    throw new Error(body?.detail ?? body?.title ?? `The server returned ${response.status}.`);
  }
  message.textContent = body.restartRequired
    ? 'Saved successfully. Restart the Office Converter service to apply the change.'
    : 'Saved successfully.';
  message.className = 'ok';
}

authenticationForm.addEventListener('submit', async event => {
  event.preventDefault();
  const submit = event.submitter;
  submit.disabled = true;
  const originalText = submit.textContent;
  submit.textContent = 'Saving…';
  try {
    await showMutationResult(await fetch('/api/admin/authentication', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        adminGroups: lines(adminGroupsInput.value)
      })
    }));
  } catch (error) {
    message.textContent = error.message;
    message.className = 'warn';
  } finally {
    submit.disabled = false;
    submit.textContent = originalText;
  }
});

bannerForm.addEventListener('submit', async event => {
  event.preventDefault();
  const submit = event.submitter;
  submit.disabled = true;
  const originalText = submit.textContent;
  submit.textContent = 'Saving…';
  try {
    await showMutationResult(await fetch('/api/admin/banner', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message: bannerMessageInput.value })
    }));
  } catch (error) {
    message.textContent = error.message;
    message.className = 'warn';
  } finally {
    submit.disabled = false;
    submit.textContent = originalText;
  }
});

localLoginForm.addEventListener('submit', async event => {
  event.preventDefault();
  const submit = event.submitter;
  submit.disabled = true;
  const originalText = submit.textContent;
  submit.textContent = 'Signing in…';
  try {
    const response = await fetch('/api/local-admin/login', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: localUsernameInput.value, password: localPasswordInput.value })
    });
    if (!response.ok) {
      throw new Error(response.status === 401
        ? 'Incorrect username or password.'
        : `The server returned ${response.status}.`);
    }
    localPasswordInput.value = '';
    await loadAdminConsole();
  } catch (error) {
    message.textContent = error.message;
    message.className = 'warn';
  } finally {
    submit.disabled = false;
    submit.textContent = originalText;
  }
});

logoutButton.addEventListener('click', async () => {
  logoutButton.disabled = true;
  logoutButton.textContent = 'Signing out…';
  try {
    let response = await fetch('/api/logout', { method: 'POST' });
    // Older installed servers exposed only the break-glass logout route. Retain this
    // fallback while an updated browser bundle and backend may overlap during deployment.
    if (response.status === 404)
      response = await fetch('/api/local-admin/logout', { method: 'POST' });
    if (!response.ok) {
      throw new Error(`The server returned ${response.status}.`);
    }
    adminConsole.hidden = true;
    logoutButton.hidden = true;
    localLoginSection.hidden = false;
    localLoginForm.reset();
    statusList.replaceChildren();
    auditBody.replaceChildren();
    message.textContent = 'You have signed out.';
    message.className = 'ok';
    localUsernameInput.focus();
  } catch (error) {
    message.textContent = `Sign out failed: ${error.message}`;
    message.className = 'warn';
  } finally {
    logoutButton.disabled = false;
    logoutButton.textContent = 'Sign out';
  }
});

windowsLoginButton.addEventListener('click', async () => {
  windowsLoginButton.disabled = true;
  const originalText = windowsLoginButton.textContent;
  windowsLoginButton.textContent = 'Signing in…';
  try {
    const response = await fetch('/api/windows-login', { method: 'POST' });
    if (!response.ok)
      throw new Error(`The server returned ${response.status}.`);
    await loadAdminConsole();
  } catch (error) {
    message.textContent = `Windows sign-in failed: ${error.message}`;
    message.className = 'warn';
  } finally {
    windowsLoginButton.disabled = false;
    windowsLoginButton.textContent = originalText;
  }
});

localAdminPasswordForm.addEventListener('submit', async event => {
  event.preventDefault();
  if (newLocalPasswordInput.value !== confirmLocalPasswordInput.value) {
    message.textContent = 'The new password and confirmation do not match.';
    message.className = 'warn';
    return;
  }
  const submit = event.submitter;
  submit.disabled = true;
  const originalText = submit.textContent;
  submit.textContent = 'Saving…';
  try {
    const response = await fetch('/api/admin/local-admin-password', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ newPassword: newLocalPasswordInput.value })
    });
    if (!response.ok) {
      const body = await response.json().catch(() => null);
      throw new Error(body?.detail ?? body?.title ?? `The server returned ${response.status}.`);
    }
    localAdminPasswordForm.reset();
    message.textContent = 'Break-glass password updated.';
    message.className = 'ok';
  } catch (error) {
    message.textContent = error.message;
    message.className = 'warn';
  } finally {
    submit.disabled = false;
    submit.textContent = originalText;
  }
});

loadAdminConsole();
