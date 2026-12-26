# Self-hosted LMS Workspace

For CE web apps and Browser Mode, see [Application Workspace web apps](#application-workspace-web-apps).

Workspace gives users a launcher for assigned web applications and saved RDP or VNC desktops. A Workspace account can use its own passkey or authenticator and does not require a Linux account.

## Open the launcher

1. Choose a dedicated HTTPS hostname for consumers. Keep your existing LMS administration hostname.
2. Route the new hostname to the existing LMS web service using your existing HTTPS ingress. Preserve the original host and HTTPS scheme. With Edge Gateway, use the existing shared relay and a pass-through service for the launcher hostname. Workspace handles sign-in on that hostname.
3. Set the LMS service configuration value `Workspace:Origin` to that origin, for example `https://apps.example.org`. With environment configuration use `Workspace__Origin`. Restart the LMS application after changing this value.
4. Open `https://apps.example.org/apps`. Register passkeys on the intended permanent hostname. `Workspace:IdleMinutes` defaults to 30 and `Workspace:MaximumMinutes` defaults to 480.

## Give someone access

In **Edge Gateway → Workspace → Workspace users**, add their email and verify their authenticator during enrolment. They can then sign in on the launcher and choose **Sign-in settings → Add a passkey**. An administrator can reset their authenticator or disable their account here. Use **Workspace groups** to assign the same resources to multiple users.

For a web app, edit the existing Edge Gateway service, select **Workspace** as its access policy, and apply the route. This immediately requires a valid Workspace grant. Use a dedicated application hostname with a loopback-only backend. Check that the application has no other public ingress or external port mapping. For a remote backend, secure its own ingress and use a private loopback listener on the gateway. An independent path to the application is outside the gateway’s control.

In **Edge Gateway → Workspace**, choose the application or a saved RDP or VNC connection you own. Give it a display name, select the users or groups, turn on **Available in Workspace**, and save. Desktop launches use the saved connection’s dedicated credential. A live managed-LMS screen share is a separate service.

Enable **Forward verified identity** only for applications explicitly configured to trust the gateway’s X-LMS-User or X-LMS-Email header. Applications with their own identity provider can use their native single sign-on. Other applications can prompt for their own login.

Users can search the launcher, mark favourites and reopen recent resources. Opening another assigned resource reuses the current session. Removing an assignment or disabling the account denies future authorisation checks. The desktop session monitor terminates sessions that lose access. Unpublishing removes the catalogue entry and grants. The underlying Edge Gateway service retains its configured access policy and the underlying desktop connection remains available to its owner.

For a sensitive resource, enable **Require sign-in within five minutes of launch**. When prompted, sign in again and open the resource.

## Application Workspace web apps

In Community Edition, go to **Application Workspace → Web apps** and choose **Find service**. Select the service, enter the starting path including any query or fragment, and choose who can open it. The tile is visible to everyone with CE Workspace access. The selected policy controls launch. The app can still require its own sign-in.

| Opening mode | When to use it | What the browser sees |
| --- | --- | --- |
| Browser Mode | For normal scrolling, text selection and local rendering, choose **Browser Mode** and publish. No Edge Gateway route, DNS change or Chromium installation is required. | An isolated frame in a new tab at the current LMS address. |
| Compatibility Mode | Use this when the app reads its original URL, requires browser storage, uses dynamic module imports or cannot run in the isolated frame. | A private Chromium window streamed through LMS. Requires Docker Engine on the LMS host. |
| Browser Mode · hostname | For a trusted app that supports a reverse proxy and needs a full browser origin. | A normal tab at the dedicated HTTPS address. |

### Closing and resuming a private browser

Close the window and reopen the same tile within five minutes to return to the live page, including its scroll position and unsaved form fields. Use the same browser, LMS session, network address and LMS hostname. Closing the window leaves the app running in the background, including its connections to approved services. Use **End session** in the viewer toolbar to discard the browser immediately, particularly on a shared device. This does not undo changes already sent to the app.

LMS remembers each app’s window width and height in this browser, separately for each LMS account. The size preference survives the end of a session. LMS limits it to the available screen when you reopen the app. If your browser opens apps in tabs or blocks local storage, it may use the default size.

Each launch needs a fresh single-use ticket and current access. An open window cannot be taken over. If several windows for one app are closed, LMS prefers the most recently detached eligible window. LMS allows up to two sessions per browser sign-in and three across the server. Opening another app at capacity can release your oldest detached session. Access expiry, sign-out, revocation, changing the publication, 15 minutes without viewer input or an hour from first launch can end a session. Reopening never extends the original one-hour limit. Save important work before leaving. No session is restored after an LMS, container or host restart.

### How Compatibility Mode runs

Use **Docker entries** to check that the local Docker Engine is running. LMS needs the local Docker CLI and socket with its existing permissions. On first use LMS fetches the pinned Microsoft Playwright image from the Microsoft Container Registry if missing. The image stays cached for later launches. If the container cannot start, LMS shows an error and keeps the app closed. Browser Mode and Windows applications work independently.

Each session gets its own disposable container with a non-root Chromium process, the Chromium sandbox, a read-only root filesystem, temporary storage and limits of one CPU, 768 MiB of memory and 192 processes. The only network interface is loopback. Private sockets relay traffic to the exact published service addresses and ports. No host network, Docker control socket, host browser profile or public debugging port is shared with the browser. A published service can still receive requests from the app for as long as the session is running. Only authorise services you trust.

### Live updates in Compatibility Mode

Some dashboards load normally and then report a Server-Sent Events (SSE) error. They may use a second port for live data or redirect an event request to a listener on the device’s IP address. Chromium handles the stream and reconnects itself. Workspace blocks connections outside the published services.

When this happens, a publisher can review the requested service in the Workspace toolbar. Check the scheme, address and port against the device configuration before choosing **Allow service and reopen**. This adds the entire service to the app’s additional services for all users, ends the app’s open sessions and reopens it with the same sign-in rules. Choose **Dismiss** to leave access unchanged. To withdraw access, go to **Web apps → Published web apps** and select **Remove service** beside the address.

LMS can offer an address only for the original hostname or its pinned private IP, using the same scheme. It excludes management ports and services flagged as internal or unsafe. A listener on the LMS machine must also be eligible in service discovery. The four-service limit still applies. LMS does not save the event path or query string or override the device’s certificate and cross-origin checks. If the stream runs on another host, review that service separately using the service picker.

### Browser Mode through LMS

The mode is your choice. Discovery identifies the service and its private address. It cannot determine whether the app supports a proxy. Existing web apps keep their saved mode.

LMS opens an authenticated Workspace connection with a single-use ticket. The server proxies HTTP and WebSocket requests to the selected service and up to four approved additional services. Each destination is pinned to its saved IP address. Management ports are excluded. HTTPS upstream certificates must validate. HTTP remains unencrypted between LMS and an HTTP backend. Only publish services you trust and only add services whose data the app may read.

The app runs JavaScript in a sandbox without access to the LMS document or its cookies. LMS holds backend cookies separately per service and window. The proxy handles common scripts, styles, images, links, forms, fetch, XHR, WebSockets and same-origin HTTP redirects. It preserves the entry path and query on the backend and the fragment in the frame. Scripts that inspect the browser's full address still see the LMS frame URL. Browser storage, service workers, embedded frames and direct network requests are blocked.

Use Compatibility Mode if the app needs unsupported features. Proxy limits include 2 MiB request bodies, 12 MiB HTTP responses, 16 concurrent requests including up to three WebSockets, and a 45-second HTTP timeout. The session ends on revocation, expiry, 15 minutes without requests or an hour after launch. Closing the window discards its backend cookies.

### Optional dedicated hostname

1. In **Edge Gateway**, choose a dedicated HTTPS hostname for one app. Keep it separate from LMS, the sign-in service and other apps. Use the **Application Workspace** access policy. The separate **Workspace** policy above is for assigned users.
2. Set the backend to the service's protocol, private IP and port. For HTTPS the upstream certificate must be trusted and valid for that address. Leave the path prefix, source override and user and group lists empty. Set any LAN or IP restrictions and apply the route. Make sure its DNS and HTTPS setup work from the user's browser.
3. In **Application Workspace → Web apps**, choose the same service and select **Browser Mode** with the matching hostname. For apps with additional services choose Browser Mode through LMS or Compatibility Mode.
4. Open the tile from **Applications**. A fresh browser without a launch grant should be refused at the app hostname. For an app that redirects back to its internal name, configure its external base URL or use Compatibility Mode.

### Switch an existing web app

If you can publish apps, select **Browser Mode** or **Compatibility Mode** on the application tile or in **Web apps → Published web apps**. The highlighted mode stays active until you choose **Save**. Saving switches the app for everyone and ends its current Workspace sessions. The tile, launch path and sign-in rules stay the same. Choose **Cancel** to keep the existing mode.

Choose **This LMS address** when offered a choice of destinations. If you want a separate address instead, **Optional hostname** opens a prefilled route in Edge Gateway. Review the destination, hostname and network restrictions there. Saving an enabled route in Edge Gateway updates DNS and routing. Return to Workspace and reopen the mode selector to see a matching hostname.

Workspace does not create DNS records or change gateway routes when you publish or switch modes. Protect the backend separately if users must only be able to reach it through the gateway.

### Dedicated hostname sessions

A dedicated hostname uses a one-time launch code valid for 25 seconds. The app host receives a secure, HTTP-only cookie. The gateway strips it and LMS cookies before forwarding to the backend. Access expires after 15 minutes of inactivity, after at most one hour, or when the original session expires, whichever comes first. A change in client IP requires a fresh launch. For temporary IP approval both addresses must match.

Logout, unpublishing, a mode change or an LMS restart invalidates access for subsequent requests. An upgraded WebSocket can remain open until it closes or reaches the gateway's 15-minute stream limit. The dedicated hostname can retain the application's own cookies and local storage. Sign out of the app itself on shared devices.
