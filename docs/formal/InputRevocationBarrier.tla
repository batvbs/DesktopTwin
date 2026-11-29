------------------------ MODULE InputRevocationBarrier ------------------------
EXTENDS Integers, Sequences

\* Production mapping:
\* PublishRevoke/RenewExpired -> RelativeInputSession.SetForegroundLease and
\*   InputPacketQueue.Revoke (queue clearing and version advance are atomic).
\* Inspect/ResetReply -> RelativeInputPump's captured revocation and its ack.
\* Drain/PreWrite -> version-guarded dequeue and the final pre-write check.
\* ResetWrite/GrantWrite/InputWrite -> InputLease.Apply at the receiver.
\* Write and reply are separate steps: the UI may revoke during any exchange.
\* InputWrite may race a revocation after PreWrite; it is already in flight and
\* must be followed by a reset before input from the next version is delivered.
\* Durability=FALSE models the former deadline-only observer.
\* AckLatest=TRUE is a deliberately broken mutation: acknowledging the current
\* version after an old reset reply can consume a revocation during that IO.
CONSTANTS Durability, AckLatest, MaxRevocations, MaxQueue
VARIABLE s
vars == <<s>>
Empty == [epoch |-> -1, kind |-> "None"]
Kinds == {"Down", "Up", "Move"}

Init == s = [ui |-> "Idle", epoch |-> 0, ack |-> 0, reset |-> 0,
             target |-> 0, snapshot |-> FALSE, armed |-> FALSE,
             remoteArmed |-> FALSE, held |-> -1, q |-> <<>>, local |-> Empty,
             pc |-> "Snapshot", mode |-> "Normal", bad |-> FALSE, tick |-> 0]

Grant == /\ s.ui = "Idle" /\ s' = [s EXCEPT !.ui = "Active"]
PublishRevoke ==
    /\ s.ui # "Idle" /\ s.epoch < MaxRevocations
    /\ s' = [s EXCEPT !.ui = "Idle", !.epoch = @ + 1, !.q = <<>>]
Expire == /\ s.ui = "Active" /\ s' = [s EXCEPT !.ui = "Expired"]
RenewExpired ==
    /\ s.ui = "Expired" /\ s.epoch < MaxRevocations
    /\ s' = [s EXCEPT !.ui = "Active", !.epoch = @ + 1, !.q = <<>>]
Enqueue(kind) ==
    /\ s.ui = "Active" /\ Len(s.q) < MaxQueue
    /\ s' = [s EXCEPT !.q = Append(@, [epoch |-> s.epoch, kind |-> kind])]

Snapshot == /\ s.pc = "Snapshot"
            /\ s' = [s EXCEPT !.snapshot = (s.ui = "Active"), !.pc = "Inspect", !.tick = 1 - @]
Inspect ==
    /\ s.pc = "Inspect"
    /\ IF Durability /\ s.epoch # s.ack
       THEN s' = [s EXCEPT !.target = s.epoch, !.mode = "Barrier", !.pc = "ResetWrite"]
       ELSE s' = [s EXCEPT !.ack = IF Durability THEN @ ELSE s.epoch, !.pc = "Authorize"]
Authorize ==
    /\ s.pc = "Authorize"
    /\ IF s.snapshot = s.armed THEN s' = [s EXCEPT !.pc = "PostAuth"]
       ELSE IF s.snapshot THEN s' = [s EXCEPT !.pc = "GrantWrite"]
       ELSE s' = [s EXCEPT !.target = s.ack, !.mode = "Normal", !.pc = "ResetWrite"]

ResetWrite ==
    /\ s.pc = "ResetWrite"
    /\ s' = [s EXCEPT !.remoteArmed = FALSE, !.held = -1,
               !.reset = IF s.target > @ THEN s.target ELSE @, !.pc = "ResetReply"]
ResetReply ==
    /\ s.pc = "ResetReply"
    /\ s' = [s EXCEPT !.armed = FALSE,
               !.ack = IF s.mode = "Barrier" THEN (IF AckLatest THEN s.epoch ELSE s.target) ELSE @,
               !.pc = "Snapshot"]
GrantWrite == /\ s.pc = "GrantWrite"
              /\ s' = [s EXCEPT !.remoteArmed = TRUE, !.pc = "GrantReply"]
GrantReply == /\ s.pc = "GrantReply"
              /\ s' = [s EXCEPT !.armed = TRUE, !.pc = "PostAuth"]
PostAuth ==
    /\ s.pc = "PostAuth"
    /\ IF s.epoch # s.ack THEN s' = [s EXCEPT !.pc = "Snapshot"]
       ELSE IF s.armed THEN s' = [s EXCEPT !.pc = "Drain"]
       ELSE s' = [s EXCEPT !.q = IF s.ui = "Active" THEN @ ELSE <<>>, !.pc = "Snapshot"]

Drain ==
    /\ s.pc = "Drain"
    /\ IF s.epoch # s.ack \/ Len(s.q) = 0 THEN s' = [s EXCEPT !.pc = "Snapshot"]
       ELSE s' = [s EXCEPT !.local = Head(s.q), !.q = Tail(@), !.pc = "Validate"]
Validate ==
    /\ s.pc = "Validate"
    /\ IF s.ui = "Active" THEN s' = [s EXCEPT !.pc = "PreWrite"]
       ELSE s' = [s EXCEPT !.q = IF s.epoch = s.ack THEN <<>> ELSE @,
                           !.target = s.ack, !.mode = "Normal", !.pc = "ResetWrite"]
PreWrite ==
    /\ s.pc = "PreWrite"
    /\ s' = [s EXCEPT !.pc = IF s.epoch # s.ack THEN "Snapshot" ELSE "InputWrite"]
InputWrite ==
    /\ s.pc = "InputWrite"
    /\ s' = [s EXCEPT !.held = IF ~s.remoteArmed THEN @
                               ELSE IF s.local.kind = "Down" /\ @ = -1 THEN s.local.epoch
                               ELSE IF s.local.kind = "Up" THEN -1 ELSE @,
                       !.bad = (@ \/ (s.remoteArmed /\ s.local.epoch > s.reset)),
                       !.pc = "InputReply"]
InputReply == /\ s.pc = "InputReply" /\ s' = [s EXCEPT !.pc = "Drain"]

Pump == Snapshot \/ Inspect \/ Authorize \/ ResetWrite \/ ResetReply
        \/ GrantWrite \/ GrantReply \/ PostAuth \/ Drain \/ Validate
        \/ PreWrite \/ InputWrite \/ InputReply
Next == Grant \/ PublishRevoke \/ Expire \/ RenewExpired
        \/ (\E k \in Kinds : Enqueue(k)) \/ Pump
\* Fair pump/IO progress, not a promise about OS scheduling or failed IO.
Spec == Init /\ [][Next]_vars /\ WF_vars(Pump)

TypeOK == /\ s.ui \in {"Idle", "Active", "Expired"}
          /\ <<s.epoch, s.ack, s.reset, s.target>> \in [1..4 -> 0..MaxRevocations]
          /\ s.held \in -1..MaxRevocations
          /\ <<s.snapshot, s.armed, s.remoteArmed, s.bad>> \in [1..4 -> BOOLEAN]
          /\ s.tick \in 0..1 /\ Len(s.q) <= MaxQueue
          /\ s.q \in Seq([epoch : 0..MaxRevocations, kind : Kinds])
          /\ s.local \in {Empty} \cup [epoch : 0..MaxRevocations, kind : Kinds]
          /\ s.mode \in {"Barrier", "Normal"}
          /\ s.pc \in {"Snapshot", "Inspect", "Authorize", "ResetWrite", "ResetReply",
                        "GrantWrite", "GrantReply", "PostAuth", "Drain", "Validate",
                        "PreWrite", "InputWrite", "InputReply"}
FreshInputFollowsReset == ~s.bad
NoStaleHeldWhenReady ==
    (s.pc = "Drain" /\ s.ui = "Active" /\ s.epoch = s.ack /\ s.remoteArmed)
      => (s.held = -1 \/ s.held = s.epoch)
AcknowledgedResetWasSent == s.ack <= s.reset
RevokedInputEventuallyReleased ==
    \A e \in 0..MaxRevocations : (s.held = e /\ s.epoch > e) ~> (s.held # e)
=============================================================================
