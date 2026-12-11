<?php
// Has the local followers of a Pixelfed account (people on the same Pixelfed server) follow its new account too,
// using Pixelfed's own pipeline for accounts that moved: it records each follow and sends a Follow, signed as
// each follower, to the new account. They keep following the old account. Run with Pixelfed's tinker; see
// docs/MIGRATING_FROM_PIXELFED.md (Moving One Account).
//
//   PF_USERNAME   the Pixelfed account (required)
//   NEW_ACTOR     the new account's actor URL, such as https://studiofed.example/users/name (required)
//   SEND          set to 1 to do it; otherwise it only counts (a dry run)
//
// This acts on other people's accounts: each of them finds a new follow they didn't make.

use App\Jobs\MovePipeline\MoveMigrateFollowersPipeline;
use App\Util\ActivityPub\Helpers;
use Illuminate\Support\Facades\DB;

$username = getenv('PF_USERNAME') ?: throw new RuntimeException('Set PF_USERNAME.');
$target = getenv('NEW_ACTOR') ?: throw new RuntimeException('Set NEW_ACTOR.');
$send = getenv('SEND') === '1';

$me = DB::table('profiles')->whereNull('domain')->whereNull('deleted_at')->where('username', $username)->first()
    ?? throw new RuntimeException("No local Pixelfed account named {$username}.");
$actor = rtrim(config('app.url'), '/') . "/users/{$me->username}";
$new = Helpers::profileFetch($target) ?? throw new RuntimeException("Couldn't fetch {$target}.");

$localFollowers = fn ($id) => DB::table('followers')
    ->join('profiles', 'profiles.id', '=', 'followers.profile_id')
    ->where('followers.following_id', $id)
    ->whereNotNull('profiles.user_id')
    ->whereNull('profiles.deleted_at')
    ->count();

$before = $localFollowers($new->id);
echo "Local followers of {$actor}: {$localFollowers($me->id)}; already following {$target}: {$before}\n";

if (! $send) {
    echo "Dry run: nothing changed. Run again with SEND=1.\n";
    return;
}

(new MoveMigrateFollowersPipeline($target, $actor))->handle();
echo "Now following {$target}: {$localFollowers($new->id)} (was {$before}). Pixelfed's queue workers send the Follows.\n";
