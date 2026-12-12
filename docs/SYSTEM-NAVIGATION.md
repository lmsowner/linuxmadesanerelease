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
