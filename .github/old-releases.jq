# The releases the release workflow removes (release.yml, "Remove old releases"), oldest first, one tag a line.
# Input: [{"tagName": "v20261221011455", "publishedAt": "2026-12-21T01:18:01Z"}, ...]   Argument: $now (Unix seconds).
#
# Kept: the newest 10, every release younger than 14 days, and the 3 newest that have been out 48 hours: what the
# updaters of stable servers install now, and the next below it should one be refused. Anything that is not a PinBot
# release tag (v + 14 digits) is never touched. CI runs this against made-up releases (ci.yml, job "image").
def age: $now - (.publishedAt | fromdateiso8601);
(map(select(.tagName | test("^v[0-9]{14}$"))) | sort_by(.tagName) | reverse) as $all
| ($all | map(select(age >= 48 * 3600)) | .[0:3] | map(.tagName)) as $settled
| $all
| to_entries
| map(select(.key >= 10 and (.value | age) >= 14 * 86400 and ((.value.tagName as $t | $settled | index($t)) == null)))
| reverse
| .[].value.tagName
