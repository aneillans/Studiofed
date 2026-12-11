<?php
// Lists the accounts a Pixelfed account follows, one actor URL per line, for Studiofed's follow-accounts command.
// Read-only. Run with Pixelfed's tinker; see docs/MIGRATING_FROM_PIXELFED.md (Moving One Account).
//
//   PF_USERNAME   the Pixelfed account (required)

use Illuminate\Support\Facades\DB;

$username = getenv('PF_USERNAME') ?: throw new RuntimeException('Set PF_USERNAME.');
$me = DB::table('profiles')->whereNull('domain')->whereNull('deleted_at')->where('username', $username)->first()
    ?? throw new RuntimeException("No local Pixelfed account named {$username}.");
$base = rtrim(config('app.url'), '/');

$rows = DB::table('followers')
    ->join('profiles', 'profiles.id', '=', 'followers.following_id')
    ->where('followers.profile_id', $me->id)
    ->whereNull('profiles.deleted_at')
    ->where(fn ($q) => $q->whereNull('profiles.status')->orWhere('profiles.status', '!=', 'delete'))
    ->select('profiles.username', 'profiles.domain', 'profiles.remote_url')
    ->get();

echo "# Accounts {$username} follows on {$base}: {$rows->count()}\n";
foreach ($rows as $p) {
    echo ($p->domain === null ? "{$base}/users/{$p->username}" : $p->remote_url), "\n";
}
