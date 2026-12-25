using Microsoft.AspNetCore.SignalR;
using WowzaSample.Models;
using WowzaSample.Services;

namespace WowzaSample.Hubs
{
    /// <summary>
    /// Signaling state machine. All shared state lives in the thread-safe
    /// <see cref="CallRegistry"/> singleton; this class only validates and
    /// emits client events.
    /// </summary>
    public class WebRTCHub : Hub<IWebRTCHub>
    {
        private readonly CallRegistry _registry;
        private readonly IUserListBroadcaster _broadcaster;

        public WebRTCHub(CallRegistry registry, IUserListBroadcaster broadcaster)
        {
            _registry = registry;
            _broadcaster = broadcaster;
        }

        public async Task Join(string username)
        {
            // Add the new user
            _registry.AddUser(new User
            {
                Username = username,
                ConnectionId = Context.ConnectionId
            });

            // Send down the new list to all clients
            SendUserListUpdate();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            // Hang up any calls the user is in
            await HangUp(); // Gets the user from "Context" which is available in the whole hub

            // Remove the user
            _registry.RemoveUser(Context.ConnectionId);

            // Send down the new user list to all clients
            SendUserListUpdate();

            await base.OnDisconnectedAsync(exception);
        }

        public async Task CallUser(string targetConnectionId)
        {
            var callingUser = _registry.FindUser(Context.ConnectionId);
            var targetUser = _registry.FindUser(targetConnectionId);

            // Make sure the person we are trying to call is still here
            if (targetUser == null)
            {
                // If not, let the caller know
                await Clients.Caller.callDeclined(new User { ConnectionId = targetConnectionId }, "The user you called has left.");
                return;
            }

            // And that they aren't already in a call
            if (_registry.IsInCall(targetUser.ConnectionId))
            {
                await Clients.Caller.callDeclined(targetUser, string.Format("{0} is already in a call.", targetUser.Username));
                return;
            }

            // They are here, so tell them someone wants to talk
            if (callingUser != null)
            {
                await Clients.Client(targetConnectionId).incomingCall(callingUser);

                // Create an offer
                _registry.AddOffer(callingUser, targetUser);
            }
        }

        public async Task AnswerCall(bool acceptCall, string targetConnectionId)
        {
            var callingUser = _registry.FindUser(Context.ConnectionId);   // the answerer
            var targetUser = _registry.FindUser(targetConnectionId); // the original caller

            // This can only happen if the server-side came down and clients were cleared, while the user
            // still held their browser session.
            if (callingUser == null)
            {
                return;
            }

            // Make sure the original caller has not left the page yet
            if (targetUser == null)
            {
                await Clients.Caller.callEnded(new User { ConnectionId = targetConnectionId }, "The other user in your call has left.");
                return;
            }

            // Send a decline message if the callee said no
            if (acceptCall == false)
            {
                await Clients.Client(targetConnectionId).callDeclined(callingUser, string.Format("{0} did not accept your call.", callingUser.Username));
                return;
            }

            // Make sure there is still an active offer.  If there isn't, then the other use hung up before the Callee answered.
            var offerCount = _registry.RemoveOffer(targetUser.ConnectionId, callingUser.ConnectionId);
            if (offerCount < 1)
            {
                await Clients.Caller.callEnded(targetUser, string.Format("{0} has already hung up.", targetUser.Username));
                return;
            }

            // Atomically claim the call: fails if either party is already in one
            // (the original caller having accepted someone else's call is the common case).
            if (!_registry.TryStartCall(callingUser, targetUser))
            {
                await Clients.Caller.callDeclined(targetUser, string.Format("{0} chose to accept someone elses call instead of yours :(", targetUser.Username));
                return;
            }

            // Remove all the other offers for the call initiator, in case they have multiple calls out
            _registry.RemoveOffersByCaller(targetUser.ConnectionId);

            // Tell the original caller that the call was accepted
            await Clients.Client(targetConnectionId).callAccepted(callingUser);

            // Update the user list, since these two are now in a call
            SendUserListUpdate();
        }

        public async Task HangUp()
        {
            var callingUser = _registry.FindUser(Context.ConnectionId);

            if (callingUser == null)
            {
                return;
            }

            // Leave the call (if any); the registry drops it when fewer than two remain
            var peers = _registry.LeaveCall(callingUser.ConnectionId);

            // Send a hang up message to each user still in the call
            foreach (var user in peers)
            {
                await Clients.Client(user.ConnectionId).callEnded(callingUser, string.Format("{0} has hung up.", callingUser.Username));
            }

            // Remove all offers initiating from the caller
            _registry.RemoveOffersByCaller(callingUser.ConnectionId);

            SendUserListUpdate();
        }

        // WebRTC Signal Handler
        public async Task SendSignal(string signal, string targetConnectionId)
        {
            var callingUser = _registry.FindUser(Context.ConnectionId);
            var targetUser = _registry.FindUser(targetConnectionId);

            // Make sure both users are valid
            if (callingUser == null || targetUser == null)
            {
                return;
            }

            // Signal relay is only allowed between two users that share an active call
            if (_registry.AreInSameCall(callingUser.ConnectionId, targetUser.ConnectionId))
            {
                // These folks are in a call together, let's let em talk WebRTC
                await Clients.Client(targetConnectionId).receiveSignal(callingUser, signal);
            }
        }

        #region Private Helpers

        private void SendUserListUpdate()
        {
            // Coalesced broadcast: the broadcaster snapshots the registry
            // (recomputing InCall flags under the lock) and sends at most one
            // updateUserList frame per burst.
            _broadcaster.NotifyChanged();
        }

        #endregion
    }
}
