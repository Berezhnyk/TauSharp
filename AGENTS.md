## Committing and pushing

GitHub rejects pushes with GH007 when a commit uses a private email address from the local git config. Commit with the GitHub noreply identity used by the existing history instead — find one with `git log -5 --format='%an <%ae>'` (an address of the form `<id>+<username>@users.noreply.github.com`). Check before pushing with `git log -1 --format='%ae'`. If a commit used the private address, amend it rather than force-push, using the same name and email from the history:

```sh
git -c user.name="<name>" -c user.email="<noreply-email>" commit --amend --author="<name> <<noreply-email>>" --no-edit
```

This fixes both the author and the committer for that commit. Do not change the local git config for this; fix it per commit.
