<?php
// Sends a Move for a Pixelfed account to the inboxes of its followers on other servers, signed with the account's
// own key through Pixelfed's delivery queue (the key never leaves Pixelfed). The Pixelfed account itself isn't
// changed: it stays usable and isn't marked as moved. Servers that honour Move (Mastodon and those that copy it)
// switch their users' follows to the new account and unfollow the old one. Run with Pixelfed's tinker; see
// docs/MIGRATING_FROM_PIXELFED.md (Moving One Account).
//
//   PF_USERNAME   the Pixelfed account (required)
//   NEW_ACTOR     the new account's actor URL, such as https://studiofed.example/users/name (required)
//   SEND          set to 1 to send; otherwise it only checks and reports (a dry run)
//
// A Move can't be taken back: each server acts on it as it arrives.

use App\Models\Profile;
use App\Util\ActivityPub\Helpers;
use Illuminate\Support\Facades\DB;
use Illuminate\Support\Facades\Http;
use Illuminate\Support\Str;

$username = getenv('PF_USERNAME') ?: throw new RuntimeException('Set PF_USERNAME.');
$target = getenv('NEW_ACTOR') ?: throw new RuntimeException('Set NEW_ACTOR.');
$send = getenv('SEND') === '1';

$profile = Profile::whereNull('domain')->whereNull('deleted_at')->where('username', $username)->first()
    ?? throw new RuntimeException("No local Pixelfed account named {$username}.");
if (! $profile->private_key) {
    throw new RuntimeException("{$username} has no signing key.");
}
$actor = rtrim(config('app.url'), '/') . "/users/{$profile->username}";

// Receiving servers refuse the Move unless the new account lists the old one, so check first.
$new = Http::withHeaders(['Accept' => 'application/activity+json'])->timeout(15)->get($target);
$aliases = (array) ($new->json('alsoKnownAs') ?? []);
if (! $new->ok() || ! in_array($actor, $aliases, true)) {
    throw new RuntimeException("{$target} doesn't list {$actor} in alsoKnownAs (HTTP {$new->status()}). Add the alias on the new account first.");
}

$inboxes = DB::table('followers')
    ->join('profiles', 'profiles.id', '=', 'followers.profile_id')
    ->where('followers.following_id', $profile->id)
    ->whereNotNull('profiles.domain')
    ->whereNull('profiles.deleted_at')
    ->select('profiles.sharedInbox', 'profiles.inbox_url')
    ->get()
    ->map(fn ($r) => $r->sharedInbox ?: $r->inbox_url)
    ->filter()
    ->countBy()
    ->sortDesc();

echo "Move {$actor} -> {$target}\n";
echo 'Remote followers: ' . $inboxes->sum() . ', inboxes: ' . $inboxes->count() . "\n";
foreach ($inboxes->take(10) as $inbox => $count) {
    echo "  {$count}  {$inbox}\n";
}

if (! $send) {
    echo "Dry run: nothing sent. Run again with SEND=1 to send.\n";
    return;
}

$move = [
    '@context' => 'https://www.w3.org/ns/activitystreams',
    'id' => "{$actor}#moves/" . Str::uuid(),
    'type' => 'Move',
    'actor' => $actor,
    'object' => $actor,
    'target' => $target,
];
$queued = 0;
foreach ($inboxes->keys() as $inbox) {
    try {
        Helpers::sendSignedObject($profile, $inbox, $move);
        $queued++;
    } catch (Throwable $e) {
        echo "  failed: {$inbox}: " . Str::limit($e->getMessage(), 120) . "\n";
    }
}
echo "Queued {$queued} of {$inboxes->count()} (Move {$move['id']}). Pixelfed's queue workers deliver them.\n";
