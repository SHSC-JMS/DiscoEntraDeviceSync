# Entra Device Sync

This plug-in manually imports Windows devices from Intune into Disco by serial number and stores the Intune `lastSyncDateTime` in a plug-in device detail. It does not alter Disco's Active Directory `LastNetworkLogonDate`.

## Setup

1. Install the `.discoPlugin` package in Disco.
2. Open **Config > Plugins > Entra Device Sync**, enter the public HTTPS URL of the Disco server, and configure one or more `Autopilot Group Tag | Disco profile ID` mappings. A fallback profile is optional and is used only for devices without a matching Group Tag.
3. Open the plug-in page and download the setup script. Run it **as Administrator on the Disco web server**. It opens Microsoft sign-in, creates a certificate in `LocalMachine\My`, creates the application registration, grants the requested Microsoft Graph application roles, and displays the Tenant ID, Client ID and certificate thumbprint.
4. Copy those three values to the plug-in configuration page, configure optional scheduled times and/or an interval, then choose **Sync now**.

The setup script requires the Microsoft Graph PowerShell SDK. It deliberately creates no client secret. The private certificate key stays on the Disco server.

If an earlier plug-in release created the app registration before Group Tag or BitLocker recovery support, download the setup script again and run it on the Disco server as Administrator with `-ExistingClientId <the configured Client ID>`. This grants and verifies the additional application permissions on the existing service principal without creating a replacement app or certificate. The script stops with an error if any requested permission is not effective.

Entra LAPS password retrieval requires additional administrator consent for the Graph application permission `DeviceLocalCredential.Read.All`.

## Matching and data written

- Existing devices match case-insensitively by serial number.
- A new device needs a non-empty serial number and is created using its mapped Group Tag profile. An unmapped device is skipped unless a fallback profile is configured.
- Primary-user matching is opt-in per Device Profile. Select one or more profiles in the configuration page to assign a non-decommissioned Disco device to its Intune primary user. The match uses Intune's `userPrincipalName` and requires exactly one Disco user match (UPN first, then Email Address or Department Email details). Existing Disco assignments are retained unless **Overwrite existing Device Assignment** is enabled. Leaving every profile unselected disables primary-user matching.
- The plug-in stores `IntuneDeviceId`, `EntraDeviceId`, `GroupTag`, `LastSyncDateTime`, `DeviceName`, `OSVersion`, `Manufacturer` and `Model` under device-detail scope `SHSC.EntraDeviceSync`. `LastSyncDateTime` is shown as **Last Intune Checkin** in the Disco server's local time zone.
- The plug-in adds a read-only **Entra Device Sync** tab to a device page when it has stored at least one of those values.
- Scheduled sync supports a comma-separated daily local-server schedule (`HH:mm`) and/or an every-X-hours interval. The Disco task scheduler checks the configuration every minute. A shared named semaphore prevents a scheduled or manual sync from running while another Entra sync is active; the skipped scheduled run is logged.
- Choosing **Sync now** starts a background manual sync and shows its current stage plus processed-device count. The page polls the status while the sync runs, disables the manual button, and shows the final success or failure message.
- The Jobs home page displays an alert when the configured certificate is missing or expires within 30 days.
- Each sync records the number of Microsoft Entra BitLocker recovery-key records for each matched device. When the count is non-zero, the device page shows an **Entra BitLocker Recovery** button. It lists recovery-key metadata and displays a password only after an authorised user explicitly selects that key. The setup script requires administrator consent for `BitlockerKey.Read.All` because password retrieval cannot use the basic metadata permission.
- An **Entra LAPS Password** button appears for devices with a recorded Entra device ID. It shows Microsoft Entra LAPS backup/refresh metadata, then retrieves and decodes the password only when an authorised user selects **Reveal Password**.
