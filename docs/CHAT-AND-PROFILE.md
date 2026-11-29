# Chat and profile tools

Select a Steam account. Open **AFK replies** for private replies, shared Groq prompts, and profile comment monitoring. Open **Groups** for group replies, membership controls, and Group Regulars.

- **Group replies** rotate three saved messages per room and mention the sender. Choose a cooldown and exclude any chat that should receive neither AI nor preset replies. The worker can recover recent messages missed by Steam notifications.
- **Friend welcomes** are configured in **Settings**. A welcome is sent after HourBoostr automatically accepts an incoming friend request. A delivery failure does not trigger a retry.
- **Group Regulars** watches only the groups you select. A person qualifies after activity on three separate UTC dates within 14 days in the same group and submitting the opt-in command shown in the dashboard. Each request needs your confirmation. One request per account can be sent through the feature in 24 hours.
- **Profile comment inbox** checks Steam every 30 seconds while the account is connected. It ignores old comments, filters detected links locally, and asks Groq to screen eligible text. The private inbox lets you copy exact text and open the author’s profile. Review the text before posting it in Steam.
- **Profile display** is in **Game library**. Choose a rotation or custom status there. Steam controls which activity other users see.

## Manage Steam group memberships

1. Select **Groups** and refresh **Joined groups** if needed. The page lists group chats separately from Steam Community groups.
2. Select individual memberships or use **Select all**. Select **Leave selected**, review the names and account, then confirm. The results distinguish confirmed and unconfirmed departures.
3. To automate membership, turn on auto-join or **Check posting after auto-joining a group chat** and select **Save group settings**. Both start off. Choose which invitation sources auto-join can use and set a daily limit.
4. Use **Recent join activity** to check which invitations were accepted or skipped. Auto-join skips groups with an observed departure for that account, even when someone sends a fresh invite.

The posting check tries to send `hi` after auto-joining a group chat. Manual joins are excluded. If Steam accepts it in any verified text room, HourBoostr keeps the group. It leaves only if Steam explicitly denies every verified room. Timeouts, rate limits, incomplete room information, and existing memberships leave the group in place. Enable this setting separately if you previously used role-based auto-leave.

Group Regulars can watch up to five joined chats. Eligible participants must use the in-app opt-in command in the watched chat. Review each suggestion before sending a friend request.

![Groups page with demo group chats and Steam Community memberships](screenshots/group-tools.png)

## Steam Friends appearance

1. Select an account and open **Settings → Appearance**.
2. Pick a Friends status and display badge. Choose **Normal** to clear the badge. **Invisible** requests an offline appearance and saves the chosen badge for when you become visible again.
3. Select **Save account**. Use **Edit custom status** to open **Game library → Profile display** and set the custom non-Steam title.

**Play Together**, **Mobile**, **Big Picture**, and **VR** request display flags. Steam and the viewing client decide what appears. The appearance preview shows the local request. This feature is available in the current source build. The hosted Members demo uses simulated Steam. [Custom Steam status guide](https://hourboostr.pages.dev/guides/custom-steam-status/).

Groq is optional and off for chat replies by default. Self-hosted installations use `ai-key` for GPT and `ai-qwen-key` for Qwen. Hosted Members save their own keys under **Optional Groq replies**. See the [chatbot setup tutorial](TUTORIAL.md#configure-the-ai-chatbot) for key entry, reply settings, and previews.

Profile comment checks share the configured account and global Groq request budgets with chat replies. If screening is unavailable, eligible text appears as **Needs review**. The inbox shows up to 40 recent entries for seven days. **Pause and clear inbox** removes the saved entries and stops monitoring.
