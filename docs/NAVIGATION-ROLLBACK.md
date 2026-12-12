# Original navigation restored

The sidebar and information-architecture refactor has been withdrawn at the user’s request. The local CE and Pro UI is restored to the source immediately before that work.

This restores the original menu names/order, page headings, page tab membership and tab behaviour. The refactor’s section workspaces, breadcrumbs, nested sidebar sections, hover/disclosure controls, feature search and tab favourites are removed. Existing page content and help paths return to their original layout. Original UI documentation and website documentation source are restored as well.

This is a new forward release of the restored source, rather than an installation of an old binary. Current release packaging and dependency credits are retained. No backend service, configuration, database or permission migration is performed; unrelated Rider changes are untouched. Browser preferences created by the withdrawn refactor are no longer read; no browser-data purge is needed.

CE and Pro packages are rebuilt through the existing release workflow. CE installation on ubuntudev and package publication are verified separately. Only the current development build and the explicitly approved stable release are retained. No merge or production application deployment is performed.
