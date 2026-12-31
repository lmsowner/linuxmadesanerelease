# System and right-click navigation

Services, Search logs, AI Services, Scheduling and Runbooks are available as System tabs. System opens on Services. Power / UPS and Time remain in System. Storage is now **Backup & Storage** and still opens on Overview. Use **Backup & Storage → Backup & Restore** for backup plans and recovery. Open **Networking → Proxy Servers** to manage proxies. Both tabs are also available under **Host LMS** in the right-click menu. The separate Services, AI Services, Scheduling and Runbooks sidebar entries are removed; other sidebar entries and the saved ordering of remaining entries stay in place.

Use **File Sharing → SFTP Server** to manage the local server. Saved remote connections remain under **Hosts → SFTP Hosts**.

Right-click the sidebar or a page heading and open **Host LMS**. Expand a page to reach its tabs and subtabs. For example, **Host LMS → Hosts → Remote Desktop (RDP/VNC)** or **Host LMS → System → AI Services → Providers**. Each section also offers **Open [section]**. The existing saved-host, terminal, file-browser and display menus remain available alongside Host LMS.

Use Up/Down to move within a menu, Right to enter a submenu, Left to return and Escape to dismiss. Touch users can use the existing mobile sidebar and page tabs. Navigation does not execute commands or change a managed host.

| Previous location | New sidebar/tab location | Existing URL (preserved) | New URL |
| --- | --- | --- | --- |
| System → Backup & Restore | Backup & Storage → Backup & Restore | `/system/backup` | `/storage?nav-storage-1=backup` |
| Networking toolbar | Networking → Proxy Servers | `/home-lab/proxy-servers` | `/network/proxy-servers` |
| Network Shares | File Sharing | `/shares` | `/shares` |
| SFTP Server | File Sharing → SFTP Server | `/sftp-server` | `/shares?nav-sharemounts-1=sftp-server` |
| Services | System → Services | `/services` | `/system/services` |
| Search logs buttons | System → Search logs | `/logs` | `/system/logs` |
| AI Services | System → AI Services | `/ai` | `/system/ai` |
| Scheduling | System → Scheduling | `/scheduling` | `/system/scheduling` |
| Runbooks | System → Runbooks | `/commands` | `/system/runbooks` |

Tab links use independently named `nav-…` query parameters so nested selections do not overwrite their parent. Existing route/query links continue to work. Only registered, enabled tabs can be selected: existing access/configuration checks are retained. Record-specific tabs, such as the settings of an opened container, are taken from the currently rendered selection rather than inventing a record link.

CE and Pro share this navigation. No backend, database, configuration or permission migration is needed. The removed summary pills and banners stay removed; this change adds no breadcrumbs or sidebar hover expansion.

## Hosts connection checks

Hosts shows **Checking…** while each row waits for a fresh result. The page checks up to four hosts at a time. A transport timeout and an incomplete page check are reported separately. A timeout does not establish that a machine is offline.

Reopen Hosts or choose **Refresh** to retry an incomplete or timed-out check. Refresh also clears completed cached results. The existing SSH and HTTPS connection timeouts, credentials and host configuration are unchanged.

## Opening a managed LMS

On **Hosts**, select **Connect** beside the destination. The branded connection dialog opens in a new tab and completes setup independently. The host list, host details and right-click Connect action use the same handoff. You can switch away from Hosts or close it during setup. Check that the remote dashboard responds before starting work.

On two updated, registered LMS instances, **Hosts → Connect** uses the existing trust between the servers. On your first visit, sign in to the destination account you want to use and select **Share account and continue**. LMS opens the requested view. Subsequent visits from that source account use the saved approval. You can revoke incoming account links under **Networking → LMS Connect**.

When setting up a new account through **Copy account to servers**, leave **Share sign-in with trusted destinations** selected to link the new account as soon as its authenticator code is verified. On a registered host without saved SSH access, the source user can choose **Connect**. A destination administrator signs in, selects **Create and share a new account**, and verifies the destination authenticator code. LMS opens the requested view as the new user. Existing accounts are linked through Connect. Each destination keeps its own account, authentication settings and access policy. Older destinations can ask for an SSH login inside the connection window.

**Pairing required for direct access** means the host has a published address but cannot sign you in directly. Choose **Pair for direct access**. The same window shows the host and its published address throughout setup.

1. If prompted, sign in to the LMS you started from. The window returns to the selected host.
2. If Connect asks for an SSH login, choose a saved login or enter your Linux username and password or private key. Select **Load LMS accounts**, then choose your account on the destination. Credentials entered here are used only for this pairing.
3. Choose **Pair and connect**. LMS saves the selection and opens the view you originally requested. **Back** returns to the connection choices without saving.

When both hosts are updated, **Connect** opens the destination with the calling window’s colour palette, light or dark mode and text size. This also works through the relay. The appearance stays with that tab when you refresh. Opening the destination separately still uses its own saved preferences.

If LMS cannot verify a published domain during discovery, Connect opens the available SSH relay automatically. Once LMS verifies a domain, **Open relay** remains available if direct sign-in needs attention. A conflicting server identity still stops Connect.

An administrator can also approve trusted-network access between two specific LMS instances. On the approved source address, **Connect** verifies the destination and opens its published dashboard without choosing a personal account. This grants the same dashboard access as the SSH relay to anyone admitted by the source’s trusted network policy. It does not sign you in as a named user. Other public visitors still need to sign in.

When you are signed in to the source LMS with a passkey or authenticator, **Connect** can recover a destination account link or complete an administrator-approved link over the saved SSH connection. This works across different Linux usernames. LMS verifies the published address and checks that the destination still accepts the account before opening the dashboard. A trusted network session alone has no personal account to link.

When both servers support SSH browser sign-in, **Connect** checks the published HTTPS hostname against a fresh proof obtained over SSH. It requests one sign-in for the enabled destination LMS account that manages the same Linux login. No account pairing or registration code is needed.

The saved SSH login must already have administrator access to the LMS private socket as root or through non-interactive sudo. LMS does not change sudo rules. Personal sign-in to an MFA-protected destination needs a valid source passkey or authenticator session. Network access alone does not count as MFA. A passkey-only destination keeps its own sign-in requirement. Existing account selections still apply. The SSH relay remains available when direct sign-in is unavailable.

If setup times out, select **Retry connection** in the new tab. To reopen an interrupted connection, use **Connect** on Hosts. Avoid copying or sharing sign-in links.

## Virtualisation

In the upcoming Preview, **Virtualisation** opens the virtual machine list. **Docker Containers** keeps the existing Docker and Home Lab tabs, permissions and bookmarks. See [Virtualisation](VIRTUALISATION.md).
