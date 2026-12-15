# FleetLink implementation handoff for KFSC

Prepared for Shingly and the KFSC contributors. This is a proposed sequence. Each row should ship behind its own test gate so the existing Live board can keep receiving telemetry throughout the rollout.

## Product boundaries

KFSC is KarmaFleet's site and can retain its branding, guild policies, and deployment settings. FleetLink, the Windows forwarder, and MobiGlass should be reusable by other orgs. Keep service endpoints, org identity, branding, and Discord guild or channel settings configurable. An org using the full stack should be able to deploy it under its own name and URLs.

FleetLink and Discord are optional integrations in MobiGlass. A solo player should be able to install the app, configure MFDs, and use local telemetry and layouts day to day without pairing, signing in, or connecting to a fleet service.

Validate both setups as features are added: a solo install with FleetLink disabled, and a second org with its own branding, service URL, Discord configuration, and fleet permissions.

## Working practices

Use this checklist across KFSC, the FleetLink plugin, both Windows apps, and
the simulator.

- **Record each test build.** In the PR or existing test notes, record the
  KFSC commit and environment, pinned FleetLink plugin commit, Windows build
  IDs and artifact links, and the simulator scenario or version used. Include
  a short summary of changes and any checks still pending. Use the app's
  displayed build ID when reporting a Windows issue.
- **Make local setup repeatable.** Keep a single documented startup command
  or script for the local stack. Have it create the local data directory,
  start the API with explicit development settings, apply migrations, and
  check API health and the expected FleetLink manifest capabilities. Use the
  local stack for routine work. Reserve a separate hosted test deployment for
  checks that need real Discord accounts or hosted behavior.
- **Check contracts across repos.** When changing a telemetry field, RPC, or
  manifest capability, verify the simulator, plugin, and applicable clients
  against the same representative fixture or descriptor. Check wire
  compatibility where protobuf copies differ. Keep the plugin revision
  pinned and make compatibility changes explicit.
- **Turn real failures into targeted checks.** Add the smallest automated
  regression that catches the failure. For example, check plugin loading
  after garbage collection, or exercise isolated telemetry with two fleets
  and an org viewer.
- **Keep manual checks short.** Use the simulator and real Windows hardware
  for behavior CI cannot see, such as tray alerts, MFD controls, and the
  commander's workflow. Write the expected result and report what actually
  happened, including the build ID.
- **Define access before changing a data flow.** Record who can send or view
  it, what stops it, and what is retained. Check the permitted and denied
  cases locally before a release. Keep solo MFD operation in the acceptance
  checks when changes touch optional FleetLink or Discord features.

### Test sequence

1. **GitHub Actions** runs the unit tests and functional harnesses, including
   compatibility and access-control checks relevant to the change, then builds
   the Windows test artifacts.
2. **Proxmox Windows VM** runs the first end-to-end user pass with those artifacts,
   the telemetry simulator, and the local KFSC stack. Use a clean snapshot for
   installation and pairing checks. Record the build IDs, scenario, and results.
3. **Badger's final acceptance pass** uses the same builds on the real Windows
   machine. Confirm cockpit usability, physical MFD placement and rotation,
   WinWing controls, and any behavior that needs real hardware or gameplay.

## What is working today

Step 3 was tested against the live KFSC board with simulator data. Both Windows apps pair and forward from the same shared plugin, using separate device credentials. The companion keeps forwarding with Settings closed and exposes its controls on the main window. The standalone can run in the system tray. The loopback tests cover contention and retry when another agent owns the telemetry connection. A live plugin-update release is a separate acceptance test.

## Remaining steps

| Step | KFSC work | Badger’s app work | Acceptance test |
|---|---|---|---|
| **4. Discover open fleets** | Advertise a versioned member connection in the FleetLink manifest when enabled. Authenticate it against the paired member. Return an initial list of fleets visible to that member, then send availability updates. Add a FleetLink panel to the existing passive Live view. Show the fleet list and expose create and end controls to authorized commanders. | Add the member connection to the shared plugin. Show available fleets in FleetView and standalone status. Make availability notifications opt-in. | With the game closed, open a test fleet. An eligible member sees it, an ineligible member does not, and a member who opted out sees it only when checking manually. Close the fleet during a disconnect and verify the list clears on reconnect. |
| **5. Join and leave** | Add password, whitelist and commander-approval admission. Keep fleet membership and policy checks server-side. Return distinct pending, joined, rejected and ended states. | Add a bezel and touch action for each visible fleet. Use the Windows settings window for entering a fleet password. Surface approval status and clear fleet data on leave. | Test all three admission modes. Approve one request with the panel open, then remove the member and verify fleet-only data is cleared. |
| **6. Deliver and acknowledge an order** | Give commanders a way to send, replace and clear a text order for one member. Assign an order ID, record acknowledgement and include the current outstanding order when a member reconnects. | Display the order on FleetView and map a bezel button to **Acknowledge**. The standalone status window receives the same order. | Send one order to one member. Confirm delivery to the intended member and acknowledgement on CIC. Reconnect and verify the current order is restored without a duplicate alert. |
| **7. Assign groups and health feeds** | Add named groups and reusable presets. Start with **FPS Crew**, which grants members access to squadmates’ available health feeds. Scope subscriptions server-side, remove them immediately on membership changes and carry a freshness timestamp. | Render assigned health meters and distinguish current, stale and unavailable readings. Process the same assignments in the shared plugin for both hosts. | Put A and B in one crew and C outside it. A sees B’s health and C receives no crew feed. Disconnect B, then remove B from the crew. Check that A first sees a stale reading and then loses access. |
| **8. FleetView break-in and restore** | Reuse fleet availability, membership and closure from the earlier steps. | Let members choose a slot for opt-in break-in when a fleet is available or while joined. Restore the previous page when dismissed or ended. | Put Vitals on the left and Environment on the right. Permit break-in only on the right. Join, disconnect briefly, then leave. Verify the left is unaffected and the right restores Environment. Repeat on a remote MFD. |
| **9. Optional Game.log feed** | Keep the existing canonical log format, filter version and reconnect catch-up rules. Confirm the test vectors against the deployed version. | Add optional read-only log discovery with a path picker. Expose parsed events locally. Forward only the privacy-filtered form when sharing is enabled. | Replay a quantum arrival and a line the filter must drop. Confirm the arrival appears locally with FleetLink disabled, only the permitted line is shared, and reconnect catch-up doesn’t duplicate the alert. |

Structured headings and destinations can follow the Step 6 text-order playtest. Step 9 can move earlier if local log-derived MFD events are useful independently.

### Game.log ownership

Both Windows apps will use one shared input library for file discovery, tailing, rotation and parsing. Each host owns its file path and read settings. The input library emits typed local events that the MFD can use on its own. The FleetLink plugin consumes those events and applies the KFSC allowlist, canonical format and catch-up rules before sending anything. The existing KFSC format and privacy test vectors remain the acceptance contract.

## Telemetry audiences

- **Org-wide sharing** is the existing opt-in for showing telemetry on the org's Live board.
- **Fleet-only sharing** starts by default when the member is admitted to a live fleet. State that behavior beside the join action, show the active fleet as the sharing audience, and provide a pause control.
- Enforce the audience on the server. Only admitted members of that fleet can receive its telemetry. Leaving, removal, loss of access, or the fleet ending stops the fleet stream. Keep the member's org-wide choice independent. Fleet-only telemetry must never fall back to the org board.
- Test with two live fleets and three viewers: a member of the sharing fleet, a member of the other fleet, and a viewer on the org Live board. Only the first should receive fleet-only telemetry, and access should end immediately on removal or fleet closure.

## Future feature: forget a paired device offline

Add **Forget this device locally** to the shared FleetLink plugin and expose it in both Forwarder and MobiGlass. It should stop sharing and discovery for the current pairing, clear the locally stored credential and pairing state, and let the user pair with another server even when the original server is offline.

Show one pairing-removal button. Use **Unpair this device** when the paired server is reachable and **Forget this device locally** when it is unreachable. If the server becomes unavailable during unpairing, offer the local action with confirmation. Before forgetting locally, tell the user that the old server may still list the device and that they can revoke it there when it comes back online. Forgotten pairings must stay forgotten after restarting the app.

**Acceptance test:** Pair to a local KFSC server, stop the server, then forget the device in each host app. Restart the app and pair to another server. When the original server is back, verify its old pairing can be revoked there.

## Future feature: granular sharing permissions and fleet requirements

Let members choose which categories of telemetry to share by default for each audience. Categories could include location, ship state, player vitals, and selected Game.log events. Keep wallet reporting separately opt-in for the org.

Let commanders specify which categories their fleet requires and which are optional. Before a join request, compare those requirements with the member's baseline choices. Show the exact differences and who would receive the data. Let the member explicitly grant a fleet-specific exception, keep their choices and decline, or ask the commander to relax a requirement. Never broaden sharing automatically. Explain when an unmet requirement prevents joining.

Show the effective permissions while sharing, and notify the member when fleet requirements change. Any additional sharing requires fresh consent. Leaving or ending the fleet removes its exceptions and leaves the member's baseline choices intact. Enforce the effective permissions on the server for each audience.

**Acceptance test:** With location disabled in a member's baseline, request to join a fleet that requires location. Verify the mismatch appears before any location is shared. Grant location for that fleet, confirm the org and other fleets cannot see it, then leave and confirm the exception is cleared.

## Future feature: fleet roles and join requests

Let a commander publish the roles their fleet needs and set how many positions
are available for each. When requesting to join, a member can request an open
role or join without a preference. Show that preference in the commander's
approval queue, and let the commander confirm or change the assignment. Keep
requested and confirmed positions distinct so simultaneous requests cannot
overfill a role. Leaving the fleet releases the confirmed position.

### Ship and crew groups

Let commanders organize roles under named groups such as a particular ship.
A group can combine fixed seats and roles with a configurable shared capacity.
For example, a Perseus group can have one pilot position, two gunner slots, and
a general crew group with room for several members. Support multiple ships of
the same model as distinct groups.

Show openings by ship and role when a member requests to join. The member can
request a specific seat or a place in a shared crew group. The commander sees
that preference and confirms an assignment against the relevant capacity.

### Fleet-wide role groups

Commanders can also create groups independent of ships, such as Boarding Team,
Medical, or Recon. Group membership can overlap with ship assignments and other
groups. For example, someone can hold a general crew position on the Perseus and
also be on the Boarding Team. Show both assignments on the roster, track
capacity separately for each group, and let commanders change one assignment
independently of the others.

## Proposed Forwarder fleet panel

Use one fleet panel in the standalone Forwarder. Show available fleets and join status before admission. After joining, show the fleet and squad names, the current order and acknowledgement, a compact roster with the available telemetry, and sharing controls and permission notices. Keep fleet and org sharing visible as separate controls.

Use the same FleetLink membership, order and sharing behavior as MobiGlass. Leave screen layouts, hardware bindings and break-in to MobiGlass. Confirm the roster fields and how much fleet detail belongs in the panel before implementation.

## Future feature: Discord fleet operations

Discord is the org's primary comms channel. Start by letting members see upcoming KFSC fleets from Discord, with the start time, RSVP state, and a link to the KFSC op. Let members RSVP from Discord. In a follow-up, let authorized commanders create, reschedule, and cancel ops there. Announce changes in the appropriate Discord channel.

Keep KFSC as the source of truth for the schedule and RSVPs. Apply the same fleet visibility and commander permissions in both places, including for guild-restricted ops.

**Acceptance test:** Schedule an op in KFSC and confirm an eligible member can find it and RSVP from Discord. Reschedule it from Discord as a commander and verify the new time appears in both places. Confirm an ineligible member cannot see or change the op.

### Future feature: Discord fleet voice comms

1. **Squad and Command rooms.** Give each opted-in fleet a Discord voice category with one room per squad and a separate Command room. Let fleet members join their assigned squad room. Restrict Command to commanders and designated squad leads. Keep the server and channel configuration per org.
2. **Command push-to-talk.** Give squad leads a separate push-to-talk binding for Command while they stay connected to their Discord squad room. Use a separate audio path for command traffic so they can hear and answer Command without leaving squad voice. Validate this with two squads and a commander before designing MobiGlass controls.

Keep voice optional and outside the MobiGlass and FleetLink core. Plan a separate voice plugin that can integrate with existing services such as Discord, Mumble, or TeamSpeak. Let the chosen backend handle audio transport and routing. MobiGlass can host status and control bindings without implementing VoIP.


## First KFSC contribution

Start with a small Step 4 PR for an **opt-in member connection and a read-only fleet list**, advertised as an optional capability. Keep the current agent socket and v2 telemetry contract available. Fleet discovery and orders need to work while a member is in menus, has paused sharing or has the game closed. Give the new connection its own session lifecycle so it cannot displace the active forwarding source. Put the new controls in an additional panel on the existing passive Live view. Keep the telemetry board available, and make the first panel show fleet availability and authorized create and end controls. Add membership and orders in the later steps.

Keep the feature disabled by default, use additive database changes if a migration is needed, and test with a private test fleet. Existing clients should still pair, connect and update the Live board with the feature both off and on. Check that turning the feature off removes the additional panel and leaves the passive Live view usable. Include tests for an unauthenticated request, a valid member seeing only eligible fleets and a reconnect receiving the current list. Keep the existing pairing credential’s authorization narrow and agree how the member connection gets its own scope before enabling it on a shared server.

Badger can prepare the server changes and tests as a contributor while implementing the client against a local fixture. Ask Shingly to review membership rules and credential scope, and to help enable the feature in the shared environment if deployment or configuration access is needed. Step 4 can be reviewed and deployed disabled before join, orders or feed assignment work begins.

## First org playtest

Use one commander and two members. One runs the MFD companion and one runs the standalone. Open a test fleet, join from the MFD, send and acknowledge an order, and end the fleet. Once the group preset is ready, assign both to the same crew and verify one member’s simulator health reaches the other’s MFD.

[Current KFSC FleetLink contract](https://github.com/ShinglyGS/kfsc/blob/main/docs/fleetlink.md)
