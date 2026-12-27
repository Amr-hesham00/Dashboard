import { apiFetch } from './auth';
import { invalidateClientsCache } from './clients';

const API_BASE_URL = '/api';

function buildIntegrationUrl(platform, path) {
  const normalizedPlatform = encodeURIComponent(String(platform || '').trim());
  return `${API_BASE_URL}/integrations/${normalizedPlatform}${path}`;
}

async function requestIntegrationJson(url, options, fallbackMessage, enrichError) {
  const response = await apiFetch(url, options);
  const data = await response.json().catch(() => ({}));

  if (!response.ok) {
    const error = new Error(data.message || fallbackMessage);
    error.status = response.status;
    error.errorCode = data.errorCode;
    if (enrichError) {
      enrichError(error, data, response);
    }
    throw error;
  }

  return data;
}

/**
 * Initiates the OAuth authorization flow for the authenticated user on the specified platform.
 * Returns the provider authorization URL.
 */
export async function connectIntegrationApi(platform) {
  const data = await requestIntegrationJson(
    buildIntegrationUrl(platform, '/connect'),
    { method: 'POST' },
    'Failed to initiate platform connection.',
    (error, payload, response) => {
      error.alreadyConnected =
        payload.alreadyConnected ||
        payload.errorCode === 'already_connected' ||
        response.status === 409;
    }
  );

  return data.authorizationUrl;
}

/**
 * Returns the authenticated user's OAuth connection status and linked client accounts for the platform.
 */
export async function getIntegrationStatusApi(platform) {
  return requestIntegrationJson(
    buildIntegrationUrl(platform, '/status'),
    { method: 'GET' },
    'Failed to retrieve platform connection status.'
  );
}

/**
 * Discovers accessible advertising accounts for the authenticated user on the specified platform.
 */
export async function getIntegrationAccountsApi(platform) {
  return requestIntegrationJson(
    buildIntegrationUrl(platform, '/accounts'),
    { method: 'GET' },
    'Failed to retrieve accessible platform accounts.',
    (error, payload) => {
      error.connected = payload.connected;
    }
  );
}

/**
 * Associates a selected advertising account with a Dashboard Client.
 */
export async function selectIntegrationAccountApi(platform, clientId, accountId) {
  const data = await requestIntegrationJson(
    buildIntegrationUrl(platform, '/accounts/select'),
    {
      method: 'POST',
      body: JSON.stringify({
        clientId: Number(clientId),
        accountId: String(accountId).trim(),
      }),
    },
    'Failed to associate platform account with client.'
  );

  invalidateClientsCache();
  return data;
}

/**
 * Disconnects (deactivates) only the specified Dashboard Client's platform account association,
 * without revoking or deleting the user's OAuth connection or affecting other clients.
 */
export async function disconnectClientIntegrationApi(platform, clientId) {
  const data = await requestIntegrationJson(
    buildIntegrationUrl(platform, `/clients/${Number(clientId)}/disconnect`),
    { method: 'DELETE' },
    'Failed to disconnect platform account from client.'
  );

  invalidateClientsCache();
  return data;
}

/**
 * Disconnects the current authenticated user's OAuth connection for the specified platform.
 */
export async function disconnectIntegrationApi(platform) {
  const data = await requestIntegrationJson(
    buildIntegrationUrl(platform, '/disconnect'),
    { method: 'DELETE' },
    'Failed to disconnect platform connection.'
  );

  invalidateClientsCache();
  return data;
}

/**
 * Synchronizes one specified platform belonging to a Dashboard Client.
 */
export async function syncIntegrationPlatformApi(platform, clientId, platformId) {
  return requestIntegrationJson(
    buildIntegrationUrl(
      platform,
      `/clients/${Number(clientId)}/platforms/${Number(platformId)}/sync`
    ),
    { method: 'POST' },
    'Failed to synchronize platform data.',
    (error, payload, response) => {
      error.syncStatus = payload.syncStatus;
      error.partiallySucceeded = payload.syncStatus === 'PartiallySucceeded';
      error.inProgress =
        response.status === 409 ||
        payload.errorCode === 'sync_in_progress' ||
        payload.errorCode === 'sync_already_in_progress';
    }
  );
}
