namespace Studiofed.Web.Services;

/// <summary>
/// The privacy policy shown until an admin writes their own, as Mastodon ships one. It describes what Studiofed
/// itself stores and sends; admins should add anything their hosting adds (logs, backups, analytics) and a contact.
/// </summary>
public static class DefaultPrivacyPolicy
{
    public static string For(string domain) => Template.Replace("{domain}", domain, StringComparison.Ordinal);

    private const string Template = """
        ## What we collect

        - **Account details**: your username, display name, bio, profile picture, email address and settings. Your password is stored only as a one-way hash.
        - **What you post**: photos, captions, alt text, tags, comments, likes, albums and who you follow. Uploaded files are stored as you sent them, including any metadata inside them (such as camera details or location). The resized copies shown on the site keep only the colour profile. Remove location data before uploading if you don't want it kept.
        - **Sign-in sessions**: a session token in your browser, and when each session was last used.
        - **Requests**: like any web server, {domain} may record IP addresses and requests in its logs while operating and securing the service.

        ## How it's used

        Your information is used to run your account, show your posts to the people you choose, deliver them to other servers, and keep the service secure. It isn't sold or used for advertising.

        ## Other servers

        {domain} is part of the fediverse. When you post publicly, or to followers on other servers, your post, your profile and the media in it are sent to those servers, which store copies and may show them to their users. Followers-only posts go only to the servers of your followers. Deleting a post or your account asks those servers to delete their copies, but they may not do so.

        Studiofed has no private messages. Don't post anything you need kept private.

        ## Email

        Email is used to confirm your address, reset your password, and send notices about your account and about changes to these policies.

        ## Keeping and deleting your data

        You can edit or delete your posts at any time, and delete your account from Settings. Deleted posts and accounts are removed from {domain}, and other servers are asked to remove their copies. Server logs and backups may keep data for a limited time afterwards.

        ## Children

        You must be at least 16 (or the minimum age of digital consent where you live) to use {domain}.

        ## Changes

        If this policy changes, the date below is updated. Contact the administrators of {domain} with any questions.
        """;
}
