# Self-hosted LMS Workspace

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
