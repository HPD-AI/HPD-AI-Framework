// Writes the LiveKit protobuf golden vectors to contracts/livekit/vectors with the protobuf-es
// codec of @livekit/protocol (the JavaScript SDK's codec):
//
//   <Type>.json        representative messages: name, protobuf hex, and the protobuf-es JSON form
//   schema-<version>.json  the fields and enum values @livekit/protocol knows for every message
//                      reachable from contracts/livekit/messages.txt, so the tests can list what
//                      the pinned .proto files add on top of this package version
//
// Run from this folder: npm ci && npm run vectors. Output is deterministic (no timestamps).
// `npm run vectors -- --coverage` also prints the fields of the closure that no vector sets.
import { readFileSync, writeFileSync, mkdirSync, readdirSync, rmSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { Duration, Message } from "@bufbuild/protobuf";
import * as lk from "@livekit/protocol";

const here = dirname(fileURLToPath(import.meta.url));
const contracts = join(here, "..", "..", "contracts", "livekit");
const output = join(contracts, "vectors");
const protocolVersion = JSON.parse(readFileSync(join(here, "node_modules", "@livekit", "protocol", "package.json"), "utf8")).version;
const codecVersion = JSON.parse(readFileSync(join(here, "node_modules", "@bufbuild", "protobuf", "package.json"), "utf8")).version;
const generator = `@livekit/protocol ${protocolVersion}, @bufbuild/protobuf ${codecVersion}`;

// Every message class by its full protobuf name.
const registry = new Map();
for (const value of Object.values(lk)) {
  if (typeof value === "function" && typeof value.typeName === "string" && value.fields) {
    registry.set(value.typeName, value);
  }
}
registry.set(Duration.typeName, Duration);

// Builds a message and fails on any property the message type does not know, so a vector never
// silently loses a field this package version lacks.
function make(type, init) {
  const fields = type.fields.list();
  for (const key of Object.keys(init)) {
    const known = fields.some((f) => f.localName === key || f.oneof?.localName === key);
    if (!known) {
      throw new Error(`${type.typeName} has no field '${key}' in @livekit/protocol ${protocolVersion}`);
    }
  }

  return new type(init);
}

const bytes = (...values) => new Uint8Array(values);
const utf8 = (text) => new TextEncoder().encode(text);

// Fields some vector sets (to a value that is written), for `npm run vectors -- --coverage`.
const covered = new Set();
function cover(message) {
  const type = message.getType();
  for (const field of type.fields.list()) {
    let value;
    if (field.oneof) {
      const selected = message[field.oneof.localName];
      if (selected.case !== field.localName) {
        continue;
      }

      value = selected.value;
    } else {
      value = message[field.localName];
      const empty = value === undefined || value === 0 || value === 0n || value === false || value === "" ||
        (value instanceof Uint8Array && value.length === 0 && !field.opt) ||
        (Array.isArray(value) && value.length === 0) ||
        (field.kind === "map" && Object.keys(value).length === 0);
      if (empty && !(field.opt && value !== undefined)) {
        continue;
      }
    }

    covered.add(`${type.typeName}.${field.name}`);
    const items = field.kind === "map" ? Object.values(value) : Array.isArray(value) ? value : [value];
    for (const item of items) {
      if (item instanceof Message) {
        cover(item);
      }
    }
  }
}

const vectors = new Map();
function vector(type, name, message, options = {}) {
  if (!(message instanceof Message) || message.getType() !== type) {
    throw new Error(`vector '${name}' is not a ${type.typeName}`);
  }

  const binary = message.toBinary();
  const roundTrip = type.fromBinary(binary);
  if (!roundTrip.equals(message)) {
    throw new Error(`vector '${name}' of ${type.typeName} does not round-trip through protobuf-es`);
  }

  cover(message);
  const list = vectors.get(type.typeName) ?? [];
  if (list.some((v) => v.name === name)) {
    throw new Error(`vector '${name}' of ${type.typeName} is defined twice`);
  }

  const entry = { name, hex: Buffer.from(binary).toString("hex"), json: message.toJson() };
  if (options.omittedJsonKeys) {
    entry.omittedJsonKeys = options.omittedJsonKeys;
  }

  list.push(entry);
  vectors.set(type.typeName, list);
}

// ---------------------------------------------------------------------------------------------
// Shared building blocks.

const clientInfo = () => make(lk.ClientInfo, {
  sdk: lk.ClientInfo_SDK.DOTNET,
  version: "0.9.2",
  protocol: 18,
  os: "macOS",
  osVersion: "26.3",
  deviceModel: "arm64",
  clientProtocol: 0,
});

const audioTrack = (sid, extra = {}) => make(lk.TrackInfo, {
  sid,
  type: lk.TrackType.AUDIO,
  name: "agent-audio",
  source: lk.TrackSource.MICROPHONE,
  mimeType: "audio/opus",
  mid: "1",
  disableRed: true,
  stream: "agent",
  encryption: lk.Encryption_Type.NONE,
  audioFeatures: [lk.AudioTrackFeature.TF_NO_DTX, lk.AudioTrackFeature.TF_STEREO],
  codecs: [make(lk.SimulcastCodecInfo, { mimeType: "audio/opus", mid: "1", cid: "agent-mic" })],
  version: make(lk.TimedVersion, { unixMicro: 1764500000123456n, ticks: 3 }),
  ...extra,
});

const permission = () => make(lk.ParticipantPermission, {
  canSubscribe: true,
  canPublish: true,
  canPublishData: true,
  canPublishSources: [lk.TrackSource.MICROPHONE, lk.TrackSource.SCREEN_SHARE_AUDIO],
  canUpdateMetadata: true,
});

const agentParticipant = () => make(lk.ParticipantInfo, {
  sid: "PA_agent01",
  identity: "agent-3f9a1c2b",
  name: "Assistant",
  state: lk.ParticipantInfo_State.ACTIVE,
  tracks: [audioTrack("TR_agent01")],
  metadata: "{\"role\":\"agent\"}",
  joinedAt: 1764500000n,
  joinedAtMs: 1764500000123n,
  version: 7,
  permission: permission(),
  region: "local",
  isPublisher: true,
  kind: lk.ParticipantInfo_Kind.AGENT,
  attributes: { "lk.agent.state": "listening", "langue": "français" },
});

const sipParticipant = () => make(lk.ParticipantInfo, {
  sid: "PA_sip0001",
  identity: "sip_+15550100",
  name: "+1 555 0100",
  state: lk.ParticipantInfo_State.JOINED,
  tracks: [audioTrack("TR_sip0001", { name: "phone", audioFeatures: [] })],
  kind: lk.ParticipantInfo_Kind.SIP,
  attributes: { "sip.phoneNumber": "+15550100", "sip.callStatus": "active" },
  version: 2,
});

const room = () => make(lk.Room, {
  sid: "RM_abc123",
  name: "support-room",
  emptyTimeout: 300,
  departureTimeout: 20,
  maxParticipants: 0,
  creationTime: 1764500000n,
  creationTimeMs: 1764500000999n,
  enabledCodecs: [make(lk.Codec, { mime: "audio/opus" }), make(lk.Codec, { mime: "audio/red", fmtpLine: "111/111" })],
  metadata: "Raum für Gespräche 💬",
  numParticipants: 2,
  numPublishers: 1,
  activeRecording: false,
  version: make(lk.TimedVersion, { unixMicro: 1764500000000001n, ticks: 0 }),
});

const iceServers = () => [
  make(lk.ICEServer, { urls: ["stun:stun.example.test:3478"] }),
  make(lk.ICEServer, {
    urls: ["turn:turn.example.test:3478?transport=udp", "turns:turn.example.test:443?transport=tcp"],
    username: "1764521600:agent",
    credential: "c2VjcmV0LWZvci10ZXN0cw==",
  }),
];

const sdpOffer = "v=0\r\no=- 4611731400430051336 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\na=mid:0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:1\r\na=rtpmap:111 opus/48000/2\r\n";

const session = (type, id, mids) => make(lk.SessionDescription, { type, sdp: sdpOffer, id, midToTrackId: mids });

const addTrack = () => make(lk.AddTrackRequest, {
  cid: "agent-mic",
  name: "agent-audio",
  type: lk.TrackType.AUDIO,
  source: lk.TrackSource.MICROPHONE,
  disableRed: true,
  encryption: lk.Encryption_Type.NONE,
  stream: "agent",
  audioFeatures: [lk.AudioTrackFeature.TF_NO_DTX, lk.AudioTrackFeature.TF_STEREO],
});

const trackPublished = () => make(lk.TrackPublishedResponse, { cid: "agent-mic", track: audioTrack("TR_agent01") });

const subscription = () => make(lk.UpdateSubscription, {
  trackSids: ["TR_sip0001"],
  subscribe: true,
  participantTracks: [make(lk.ParticipantTracks, { participantSid: "PA_sip0001", trackSids: ["TR_sip0001"] })],
});

const syncState = () => make(lk.SyncState, {
  answer: session("answer", 3, { "1": "TR_sip0001" }),
  subscription: subscription(),
  publishTracks: [trackPublished()],
  dataChannels: [
    make(lk.DataChannelInfo, { label: "_reliable", id: 1, target: lk.SignalTarget.PUBLISHER }),
    make(lk.DataChannelInfo, { label: "_lossy", id: 2, target: lk.SignalTarget.PUBLISHER }),
  ],
  offer: session("offer", 4, {}),
  trackSidsDisabled: ["TR_muted01"],
  datachannelReceiveStates: [make(lk.DataChannelReceiveState, { publisherSid: "PA_sip0001", lastSeq: 41 })],
});

const clientConfiguration = () => make(lk.ClientConfiguration, {
  resumeConnection: lk.ClientConfigSetting.ENABLED,
  forceRelay: lk.ClientConfigSetting.DISABLED,
  disabledCodecs: make(lk.DisabledCodecs, { codecs: [make(lk.Codec, { mime: "video/av1" })] }),
});

const serverInfo = () => make(lk.ServerInfo, {
  edition: lk.ServerInfo_Edition.Standard,
  version: "1.14.1",
  protocol: 16,
  region: "local",
  nodeId: "ND_dev",
  agentProtocol: 1,
});

// ---------------------------------------------------------------------------------------------
// Signal connection.

vector(lk.JoinRequest, "empty", make(lk.JoinRequest, {}));
vector(lk.JoinRequest, "agent join", make(lk.JoinRequest, {
  clientInfo: clientInfo(),
  connectionSettings: make(lk.ConnectionSettings, {
    autoSubscribe: false,
    adaptiveStream: false,
    subscriberAllowPause: false,
    disableIceLite: true,
  }),
  metadata: "агент 🤖 エージェント",
  participantAttributes: { role: "agent", "lang": "日本語" },
  addTrackRequests: [addTrack()],
}));
vector(lk.JoinRequest, "resume", make(lk.JoinRequest, {
  clientInfo: clientInfo(),
  connectionSettings: make(lk.ConnectionSettings, { autoSubscribe: false, subscriberAllowPause: true }),
  reconnect: true,
  reconnectReason: lk.ReconnectReason.RR_SIGNAL_DISCONNECTED,
  participantSid: "PA_agent01",
  syncState: syncState(),
}));
vector(lk.JoinRequest, "unknown enum values", make(lk.JoinRequest, {
  clientInfo: make(lk.ClientInfo, { sdk: 99, protocol: -1, os: "linux" }),
  reconnectReason: -7,
}));

const joinBytes = make(lk.JoinRequest, { clientInfo: clientInfo() }).toBinary();
vector(lk.WrappedJoinRequest, "uncompressed", make(lk.WrappedJoinRequest, {
  compression: lk.WrappedJoinRequest_Compression.NONE,
  joinRequest: joinBytes,
}));
vector(lk.WrappedJoinRequest, "gzip", make(lk.WrappedJoinRequest, {
  compression: lk.WrappedJoinRequest_Compression.GZIP,
  joinRequest: bytes(0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x00, 0xff),
}));

const joinResponse = () => make(lk.JoinResponse, {
  room: room(),
  participant: agentParticipant(),
  otherParticipants: [sipParticipant()],
  serverVersion: "1.14.1",
  iceServers: iceServers(),
  subscriberPrimary: true,
  clientConfiguration: clientConfiguration(),
  serverRegion: "local",
  pingTimeout: 15,
  pingInterval: 5,
  serverInfo: serverInfo(),
  sifTrailer: bytes(0x00, 0xff, 0x10, 0x80),
  enabledPublishCodecs: [make(lk.Codec, { mime: "audio/opus" })],
  fastPublish: true,
});
vector(lk.JoinResponse, "room with a SIP participant", joinResponse());
vector(lk.JoinResponse, "negative ping values", make(lk.JoinResponse, { pingTimeout: -1, pingInterval: -2147483648 }));

vector(lk.ReconnectResponse, "resume", make(lk.ReconnectResponse, {
  iceServers: iceServers(),
  clientConfiguration: clientConfiguration(),
  serverInfo: serverInfo(),
  lastMessageSeq: 42,
}));

vector(lk.SessionDescription, "offer", session("offer", 1, {}));
vector(lk.SessionDescription, "answer with mids", session("answer", 2, { "0": "", "1": "TR_sip0001", "audio": "TR_x" }));

vector(lk.TrickleRequest, "candidate", make(lk.TrickleRequest, {
  candidateInit: "{\"candidate\":\"candidate:1 1 udp 2122260223 192.0.2.10 54321 typ host\",\"sdpMid\":\"1\",\"sdpMLineIndex\":0}",
  target: lk.SignalTarget.SUBSCRIBER,
}));
vector(lk.TrickleRequest, "end of candidates", make(lk.TrickleRequest, { candidateInit: "", target: lk.SignalTarget.PUBLISHER, final: true }));

vector(lk.AddTrackRequest, "audio", addTrack());
vector(lk.AddTrackRequest, "muted with deprecated fields", make(lk.AddTrackRequest, {
  cid: "mic-2",
  type: lk.TrackType.AUDIO,
  muted: true,
  disableDtx: true,
  stereo: true,
  source: lk.TrackSource.MICROPHONE,
}));

vector(lk.TrackPublishedResponse, "audio", trackPublished());
vector(lk.TrackUnpublishedResponse, "audio", make(lk.TrackUnpublishedResponse, { trackSid: "TR_agent01" }));

vector(lk.ParticipantUpdate, "join and leave", make(lk.ParticipantUpdate, {
  participants: [
    sipParticipant(),
    make(lk.ParticipantInfo, {
      sid: "PA_gone0001",
      identity: "caller",
      state: lk.ParticipantInfo_State.DISCONNECTED,
      disconnectReason: lk.DisconnectReason.SIP_TRUNK_FAILURE,
      version: 9,
      kind: 99,
    }),
  ],
}));

vector(lk.SpeakersChanged, "levels", make(lk.SpeakersChanged, {
  speakers: [
    make(lk.SpeakerInfo, { sid: "PA_sip0001", level: 0.5, active: true }),
    make(lk.SpeakerInfo, { sid: "PA_agent01", level: Math.fround(0.1), active: false }),
    make(lk.SpeakerInfo, { sid: "PA_quiet", level: 0 }),
  ],
}));

vector(lk.ConnectionQualityUpdate, "qualities", make(lk.ConnectionQualityUpdate, {
  updates: [
    make(lk.ConnectionQualityInfo, { participantSid: "PA_sip0001", quality: lk.ConnectionQuality.EXCELLENT, score: 4.5 }),
    make(lk.ConnectionQualityInfo, { participantSid: "PA_agent01", quality: lk.ConnectionQuality.LOST }),
  ],
}));

vector(lk.RoomUpdate, "metadata", make(lk.RoomUpdate, { room: room() }));

vector(lk.LeaveRequest, "client disconnect", make(lk.LeaveRequest, {
  reason: lk.DisconnectReason.CLIENT_INITIATED,
  action: lk.LeaveRequest_Action.DISCONNECT,
}));
vector(lk.LeaveRequest, "server reconnect", make(lk.LeaveRequest, {
  canReconnect: true,
  reason: lk.DisconnectReason.SERVER_SHUTDOWN,
  action: lk.LeaveRequest_Action.RECONNECT,
  regions: make(lk.RegionSettings, {
    regions: [make(lk.RegionInfo, { region: "eu-central", url: "wss://eu.example.test", distance: 1200n })],
  }),
}));
vector(lk.LeaveRequest, "resume", make(lk.LeaveRequest, { action: lk.LeaveRequest_Action.RESUME, reason: lk.DisconnectReason.STATE_MISMATCH }));

vector(lk.Ping, "ping", make(lk.Ping, { timestamp: 1764500000123n, rtt: 42n }));
vector(lk.Ping, "negative and extreme", make(lk.Ping, { timestamp: -1n, rtt: 9223372036854775807n }));
vector(lk.Pong, "pong", make(lk.Pong, { lastPingTimestamp: 1764500000123n, timestamp: 1764500000170n }));
vector(lk.Pong, "minimum", make(lk.Pong, { lastPingTimestamp: -9223372036854775808n }));

vector(lk.MediaSectionsRequirement, "three audio", make(lk.MediaSectionsRequirement, { numAudios: 3, numVideos: 0 }));
vector(lk.MediaSectionsRequirement, "zero", make(lk.MediaSectionsRequirement, {}));

vector(lk.SyncState, "resume", syncState());

vector(lk.SubscriptionPermission, "private track", make(lk.SubscriptionPermission, {
  allParticipants: false,
  trackPermissions: [
    make(lk.TrackPermission, { participantIdentity: "sip_+15550100", trackSids: ["TR_agent01"] }),
    make(lk.TrackPermission, { participantSid: "PA_egress", allTracks: true }),
  ],
}));
vector(lk.SubscriptionPermissionUpdate, "denied", make(lk.SubscriptionPermissionUpdate, {
  participantSid: "PA_other", trackSid: "TR_agent01", allowed: false,
}));
vector(lk.SubscriptionResponse, "not found", make(lk.SubscriptionResponse, {
  trackSid: "TR_missing", err: lk.SubscriptionError.SE_TRACK_NOTFOUND,
}));
vector(lk.TrackSubscribed, "first subscriber", make(lk.TrackSubscribed, { trackSid: "TR_agent01" }));

vector(lk.MuteTrackRequest, "mute", make(lk.MuteTrackRequest, { sid: "TR_agent01", muted: true }));
vector(lk.UpdateSubscription, "subscribe", subscription());
vector(lk.UpdateTrackSettings, "disable", make(lk.UpdateTrackSettings, { trackSids: ["TR_sip0001"], disabled: true, priority: 1 }));
vector(lk.UpdateParticipantMetadata, "attributes", make(lk.UpdateParticipantMetadata, {
  metadata: "{}", name: "Asistente", attributes: { "lk.agent.state": "speaking", removed: "" }, requestId: 12,
}));
vector(lk.RoomMovedResponse, "moved", make(lk.RoomMovedResponse, {
  room: room(), token: "eyJhbGciOiJIUzI1NiJ9.e30.c2ln", participant: agentParticipant(), otherParticipants: [sipParticipant()],
}));

vector(lk.RequestResponse, "trickle not found", make(lk.RequestResponse, {
  requestId: 4,
  reason: lk.RequestResponse_Reason.NOT_FOUND,
  message: "track not found",
  request: { case: "trickle", value: make(lk.TrickleRequest, { candidateInit: "{}" }) },
}));
vector(lk.RequestResponse, "add track limit", make(lk.RequestResponse, {
  requestId: 5,
  reason: lk.RequestResponse_Reason.LIMIT_EXCEEDED,
  request: { case: "addTrack", value: addTrack() },
}));
vector(lk.RequestResponse, "ok without request", make(lk.RequestResponse, { requestId: 6 }));

// SignalRequest and SignalResponse: every oneof case the client sends or handles.
const signalRequests = [
  ["offer", "offer", session("offer", 5, {})],
  ["answer", "answer", session("answer", 6, {})],
  ["trickle", "trickle", make(lk.TrickleRequest, { candidateInit: "{}", target: lk.SignalTarget.SUBSCRIBER })],
  ["addTrack", "add track", addTrack()],
  ["mute", "mute", make(lk.MuteTrackRequest, { sid: "TR_agent01", muted: true })],
  ["subscription", "subscription", subscription()],
  ["trackSetting", "track setting", make(lk.UpdateTrackSettings, { trackSids: ["TR_sip0001"], disabled: false })],
  ["leave", "leave", make(lk.LeaveRequest, { reason: lk.DisconnectReason.CLIENT_INITIATED })],
  ["subscriptionPermission", "subscription permission", make(lk.SubscriptionPermission, {})],
  ["syncState", "sync state", syncState()],
  ["ping", "legacy ping zero", 0n],
  ["ping", "legacy ping", 1764500000123n],
  ["updateMetadata", "update metadata", make(lk.UpdateParticipantMetadata, { name: "Agent" })],
  ["pingReq", "ping", make(lk.Ping, { timestamp: 1764500000123n, rtt: 40n })],
];
for (const [kase, name, value] of signalRequests) {
  vector(lk.SignalRequest, name, make(lk.SignalRequest, { message: { case: kase, value } }));
}

vector(lk.SignalRequest, "empty", make(lk.SignalRequest, {}));

const signalResponses = [
  ["join", "join", joinResponse()],
  ["answer", "answer", session("answer", 5, { "1": "TR_sip0001" })],
  ["offer", "offer", session("offer", 7, { "2": "TR_sip0002" })],
  ["trickle", "trickle", make(lk.TrickleRequest, { candidateInit: "{}", target: lk.SignalTarget.PUBLISHER })],
  ["update", "update", make(lk.ParticipantUpdate, { participants: [sipParticipant()] })],
  ["trackPublished", "track published", trackPublished()],
  ["leave", "leave", make(lk.LeaveRequest, { action: lk.LeaveRequest_Action.RESUME })],
  ["mute", "mute", make(lk.MuteTrackRequest, { sid: "TR_agent01", muted: true })],
  ["speakersChanged", "speakers changed", make(lk.SpeakersChanged, { speakers: [make(lk.SpeakerInfo, { sid: "PA_sip0001", level: 0.25, active: true })] })],
  ["roomUpdate", "room update", make(lk.RoomUpdate, { room: room() })],
  ["connectionQuality", "connection quality", make(lk.ConnectionQualityUpdate, {})],
  ["subscriptionPermissionUpdate", "subscription permission update", make(lk.SubscriptionPermissionUpdate, { participantSid: "PA_x", trackSid: "TR_y", allowed: true })],
  ["refreshToken", "refresh token", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhZ2VudCJ9.c2ln"],
  ["refreshToken", "empty refresh token", ""],
  ["trackUnpublished", "track unpublished", make(lk.TrackUnpublishedResponse, { trackSid: "TR_agent01" })],
  ["pong", "legacy pong", 1764500000170n],
  ["reconnect", "reconnect", make(lk.ReconnectResponse, { iceServers: iceServers(), lastMessageSeq: 7 })],
  ["pongResp", "pong", make(lk.Pong, { lastPingTimestamp: 1764500000123n, timestamp: 1764500000170n })],
  ["subscriptionResponse", "subscription response", make(lk.SubscriptionResponse, { trackSid: "TR_z", err: lk.SubscriptionError.SE_CODEC_UNSUPPORTED })],
  ["requestResponse", "request response", make(lk.RequestResponse, { requestId: 9, reason: lk.RequestResponse_Reason.NOT_ALLOWED })],
  ["trackSubscribed", "track subscribed", make(lk.TrackSubscribed, { trackSid: "TR_agent01" })],
  ["roomMoved", "room moved", make(lk.RoomMovedResponse, { room: room(), token: "t" })],
  ["mediaSectionsRequirement", "media sections requirement", make(lk.MediaSectionsRequirement, { numAudios: 2, numVideos: 1 })],
];
for (const [kase, name, value] of signalResponses) {
  vector(lk.SignalResponse, name, make(lk.SignalResponse, { message: { case: kase, value } }));
}

// ---------------------------------------------------------------------------------------------
// Data packets.

vector(lk.DataPacket, "user payload", make(lk.DataPacket, {
  participantIdentity: "agent-3f9a1c2b",
  destinationIdentities: ["sip_+15550100", "observer"],
  value: { case: "user", value: make(lk.UserPacket, { payload: utf8("héllo wörld"), topic: "chat", id: "msg-1" }) },
  sequence: 1,
  participantSid: "PA_agent01",
}));
vector(lk.DataPacket, "user empty payload and topic", make(lk.DataPacket, {
  kind: lk.DataPacket_Kind.LOSSY,
  value: { case: "user", value: make(lk.UserPacket, { payload: new Uint8Array(0), topic: "", startTime: 0n, endTime: 18446744073709551615n }) },
}));
vector(lk.DataPacket, "metadata map of bytes", make(lk.DataPacket, {
  participantIdentity: "agent-3f9a1c2b",
  value: { case: "user", value: make(lk.UserPacket, { payload: utf8("meta"), topic: "m" }) },
  metadata: { "trace-id": bytes(0, 1, 254, 255), "empty": new Uint8Array(0), "text": utf8("héllo") },
}));
vector(lk.DataPacket, "sip dtmf", make(lk.DataPacket, {
  participantIdentity: "sip_+15550100",
  value: { case: "sipDtmf", value: make(lk.SipDTMF, { code: 11, digit: "#" }) },
  sequence: 4294967295,
}));
vector(lk.DataPacket, "sip dtmf zero", make(lk.DataPacket, {
  value: { case: "sipDtmf", value: make(lk.SipDTMF, { code: 0, digit: "0" }) },
}));
vector(lk.DataPacket, "chat message", make(lk.DataPacket, {
  destinationIdentities: ["caller"],
  value: {
    case: "chatMessage",
    value: make(lk.ChatMessage, { id: "c-1", timestamp: 1764500000123n, editTimestamp: 0n, message: "Привет, 世界! 👋", generated: true }),
  },
}));
vector(lk.DataPacket, "transcription", make(lk.DataPacket, {
  value: {
    case: "transcription",
    value: make(lk.Transcription, {
      transcribedParticipantIdentity: "sip_+15550100",
      trackId: "TR_sip0001",
      segments: [
        make(lk.TranscriptionSegment, { id: "s1", text: "hello", startTime: 0n, endTime: 1200n, final: true, language: "en" }),
        make(lk.TranscriptionSegment, { id: "s2", text: "wie geht's", startTime: 1200n, endTime: 2400n, language: "de" }),
      ],
    }),
  },
}));
vector(lk.DataPacket, "metrics (not generated)", make(lk.DataPacket, {
  participantIdentity: "agent-3f9a1c2b",
  value: { case: "metrics", value: make(lk.MetricsBatch, { timestampMs: 1764500000123n }) },
}), { omittedJsonKeys: ["metrics"] });

vector(lk.UserPacket, "payload", make(lk.UserPacket, { payload: bytes(0, 1, 2, 253, 254, 255), topic: "binary", nonce: bytes(9, 9) }));
vector(lk.SipDTMF, "star", make(lk.SipDTMF, { code: 10, digit: "*" }));
vector(lk.ChatMessage, "edited", make(lk.ChatMessage, { id: "c-2", timestamp: 5n, editTimestamp: 6n, message: "edited", deleted: true }));
vector(lk.Transcription, "empty segments", make(lk.Transcription, { transcribedParticipantIdentity: "x" }));

// ---------------------------------------------------------------------------------------------
// Shared models on their own.

vector(lk.ClientInfo, "dotnet", clientInfo());
vector(lk.ParticipantInfo, "agent", agentParticipant());
vector(lk.TrackInfo, "audio", audioTrack("TR_agent01"));
vector(lk.Room, "room", room());
vector(lk.ICEServer, "turn", iceServers()[1]);

// ---------------------------------------------------------------------------------------------
// Server API (Twirp): RoomService.

vector(lk.CreateRoomRequest, "room with agent dispatch", make(lk.CreateRoomRequest, {
  name: "support-room",
  emptyTimeout: 300,
  departureTimeout: 20,
  maxParticipants: 10,
  metadata: "{\"ticket\":42}",
  minPlayoutDelay: 0,
  maxPlayoutDelay: 0,
  syncStreams: false,
  agents: [make(lk.RoomAgentDispatch, { agentName: "support", metadata: "{}" })],
}));
vector(lk.CreateRoomRequest, "egress (not generated)", make(lk.CreateRoomRequest, {
  name: "recorded",
  egress: make(lk.RoomEgress, {}),
}), { omittedJsonKeys: ["egress"] });
vector(lk.DeleteRoomRequest, "room", make(lk.DeleteRoomRequest, { room: "support-room" }));
vector(lk.DeleteRoomResponse, "empty", make(lk.DeleteRoomResponse, {}));
vector(lk.ListRoomsRequest, "names", make(lk.ListRoomsRequest, { names: ["a", "b", ""] }));
vector(lk.ListRoomsResponse, "rooms", make(lk.ListRoomsResponse, { rooms: [room(), make(lk.Room, { name: "empty" })] }));
vector(lk.ListParticipantsRequest, "room", make(lk.ListParticipantsRequest, { room: "support-room" }));
vector(lk.ListParticipantsResponse, "participants", make(lk.ListParticipantsResponse, { participants: [agentParticipant(), sipParticipant()] }));
vector(lk.RoomParticipantIdentity, "identity", make(lk.RoomParticipantIdentity, { room: "support-room", identity: "sip_+15550100" }));
vector(lk.RemoveParticipantResponse, "empty", make(lk.RemoveParticipantResponse, {}));
vector(lk.UpdateParticipantRequest, "permissions", make(lk.UpdateParticipantRequest, {
  room: "support-room",
  identity: "agent-3f9a1c2b",
  metadata: "{}",
  permission: permission(),
  name: "Agent",
  attributes: { tier: "gold" },
}));
vector(lk.MuteRoomTrackRequest, "mute", make(lk.MuteRoomTrackRequest, { room: "support-room", identity: "caller", trackSid: "TR_sip0001", muted: true }));
vector(lk.MuteRoomTrackResponse, "track", make(lk.MuteRoomTrackResponse, { track: audioTrack("TR_sip0001", { muted: true }) }));
vector(lk.UpdateSubscriptionsRequest, "subscribe", make(lk.UpdateSubscriptionsRequest, {
  room: "support-room",
  identity: "agent-3f9a1c2b",
  trackSids: ["TR_sip0001"],
  subscribe: true,
  participantTracks: [make(lk.ParticipantTracks, { participantSid: "PA_sip0001", trackSids: ["TR_sip0001"] })],
}));
vector(lk.UpdateSubscriptionsResponse, "empty", make(lk.UpdateSubscriptionsResponse, {}));
vector(lk.SendDataRequest, "reliable", make(lk.SendDataRequest, {
  room: "support-room",
  data: utf8("{\"type\":\"notice\"}"),
  kind: lk.DataPacket_Kind.RELIABLE,
  destinationIdentities: ["agent-3f9a1c2b"],
  topic: "notices",
  nonce: bytes(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16),
}));
vector(lk.SendDataRequest, "lossy empty topic", make(lk.SendDataRequest, { room: "r", data: bytes(0), kind: lk.DataPacket_Kind.LOSSY, topic: "" }));
vector(lk.SendDataResponse, "empty", make(lk.SendDataResponse, {}));
vector(lk.UpdateRoomMetadataRequest, "metadata", make(lk.UpdateRoomMetadataRequest, { room: "support-room", metadata: "ü" }));

// Server API (Twirp): SIP.

vector(lk.CreateSIPParticipantRequest, "dial", make(lk.CreateSIPParticipantRequest, {
  sipTrunkId: "ST_trunk01",
  sipCallTo: "+15550100",
  sipNumber: "+15550199",
  roomName: "support-room",
  participantIdentity: "sip_+15550100",
  participantName: "Caller",
  participantMetadata: "{}",
  participantAttributes: { "crm.id": "4711" },
  dtmf: "ww1234#",
  hidePhoneNumber: true,
  headers: { "X-Ticket": "42" },
  ringingTimeout: new Duration({ seconds: 30n }),
  maxCallDuration: new Duration({ seconds: 3600n, nanos: 500000000 }),
  krispEnabled: true,
  mediaEncryption: lk.SIPMediaEncryption.SIP_MEDIA_ENCRYPT_ALLOW,
  waitUntilAnswered: true,
  displayName: "",
}));
vector(lk.CreateSIPParticipantRequest, "durations", make(lk.CreateSIPParticipantRequest, {
  sipCallTo: "100",
  ringingTimeout: new Duration({ seconds: 0n, nanos: -500000000 }),
  maxCallDuration: new Duration({ seconds: 1n, nanos: 1000 }),
}));
vector(lk.SIPParticipantInfo, "answered", make(lk.SIPParticipantInfo, {
  participantId: "PA_sip0001", participantIdentity: "sip_+15550100", roomName: "support-room", sipCallId: "SCL_abc",
}));
vector(lk.TransferSIPParticipantRequest, "transfer", make(lk.TransferSIPParticipantRequest, {
  participantIdentity: "sip_+15550100",
  roomName: "support-room",
  transferTo: "tel:+15550111",
  playDialtone: true,
  headers: { "X-Reason": "escalation" },
  ringingTimeout: new Duration({ seconds: 20n, nanos: 250000000 }),
}));
vector(lk.TransferSIPParticipantResponse, "empty", make(lk.TransferSIPParticipantResponse, {}));

// ---------------------------------------------------------------------------------------------
// Fields the client reads or sends that the vectors above leave at their defaults.

vector(lk.TrackInfo, "encrypted video", make(lk.TrackInfo, {
  sid: "TR_e2ee",
  type: lk.TrackType.VIDEO,
  width: 1280,
  height: 720,
  source: lk.TrackSource.CAMERA,
  encryption: lk.Encryption_Type.GCM,
  layers: [make(lk.VideoLayer, { quality: lk.VideoQuality.HIGH, width: 1280, height: 720, bitrate: 1500000, ssrc: 4294967295 })],
  backupCodecPolicy: lk.BackupCodecPolicy.SIMULCAST,
  simulcast: true,
  disableDtx: true,
  stereo: true,
}));
vector(lk.TrackInfo, "data track type", make(lk.TrackInfo, { sid: "TR_data", type: lk.TrackType.DATA, encryption: lk.Encryption_Type.CUSTOM }));
vector(lk.ClientInfo, "browser with capabilities", make(lk.ClientInfo, {
  sdk: lk.ClientInfo_SDK.JS,
  version: "2.15.0",
  protocol: 16,
  browser: "Chrome",
  browserVersion: "142.0",
  network: "wifi",
  otherSdks: "agents-js@1.0",
  clientProtocol: 1,
  capabilities: [lk.ClientInfo_Capability.CAP_PACKET_TRAILER, lk.ClientInfo_Capability.CAP_COMPRESSION_DEFLATE_RAW],
}));
vector(lk.ParticipantInfo, "forwarded agent with capabilities", make(lk.ParticipantInfo, {
  sid: "PA_fwd",
  identity: "agent-fwd",
  kind: lk.ParticipantInfo_Kind.AGENT,
  kindDetails: [lk.ParticipantInfo_KindDetail.CLOUD_AGENT, lk.ParticipantInfo_KindDetail.FORWARDED],
  clientProtocol: 1,
  capabilities: [lk.ClientInfo_Capability.CAP_PACKET_TRAILER],
  permission: make(lk.ParticipantPermission, { hidden: true, recorder: true, agent: true, canSubscribeMetrics: true, canManageAgentSession: true }),
}));
vector(lk.JoinRequest, "publisher offer and auto subscribe", make(lk.JoinRequest, {
  connectionSettings: make(lk.ConnectionSettings, { autoSubscribe: true, adaptiveStream: true, autoSubscribeDataTrack: false }),
  publisherOffer: session("offer", 1, {}),
}));
vector(lk.JoinResponse, "alternative url", make(lk.JoinResponse, { alternativeUrl: "wss://fallback.example.test" }));
vector(lk.Room, "limits", make(lk.Room, { name: "full", maxParticipants: 4294967295, activeRecording: true }));
vector(lk.SubscriptionPermission, "all participants", make(lk.SubscriptionPermission, { allParticipants: true }));
vector(lk.UserPacket, "deprecated addressing", make(lk.UserPacket, {
  participantSid: "PA_old",
  participantIdentity: "old",
  payload: utf8("x"),
  destinationSids: ["PA_a", "PA_b"],
  destinationIdentities: ["a", "b"],
}));
vector(lk.SendDataRequest, "deprecated destination sids", make(lk.SendDataRequest, { room: "r", data: utf8("x"), destinationSids: ["PA_a"] }));
vector(lk.DataPacket, "rpc request", make(lk.DataPacket, {
  participantIdentity: "caller",
  value: { case: "rpcRequest", value: make(lk.RpcRequest, { id: "rpc-1", method: "lookup", payload: "{\"q\":1}", responseTimeoutMs: 10000, version: 1 }) },
}));
vector(lk.DataPacket, "stream chunk", make(lk.DataPacket, {
  value: { case: "streamChunk", value: make(lk.DataStream_Chunk, { streamId: "s-1", chunkIndex: 18446744073709551615n, content: bytes(1, 2, 3), version: 0, iv: new Uint8Array(0) }) },
}));
vector(lk.RequestResponse, "update metadata not allowed", make(lk.RequestResponse, {
  requestId: 12,
  reason: lk.RequestResponse_Reason.NOT_ALLOWED,
  request: { case: "updateMetadata", value: make(lk.UpdateParticipantMetadata, { name: "x", requestId: 12 }) },
}));
vector(lk.RequestResponse, "mute", make(lk.RequestResponse, {
  requestId: 13,
  request: { case: "mute", value: make(lk.MuteTrackRequest, { sid: "TR_agent01", muted: true }) },
}));
vector(lk.CreateSIPParticipantRequest, "trunk and headers", make(lk.CreateSIPParticipantRequest, {
  trunk: make(lk.SIPOutboundConfig, {
    hostname: "sip.example.test",
    destinationCountry: "US",
    transport: lk.SIPTransport.SIP_TRANSPORT_TLS,
    authUsername: "user",
    authPassword: "test-password",
    headersToAttributes: { "X-Call": "call.id" },
    attributesToHeaders: { "crm.id": "X-Crm" },
    fromHost: "agent.example.test",
  }),
  sipCallTo: "+15550100",
  toUserOverride: "15550100",
  dialtone: lk.SIPDialtone.SIP_DIALTONE_US,
  includeHeaders: lk.SIPHeaderOptions.SIP_X_HEADERS,
  displayName: "Support",
  destination: make(lk.Destination, { city: "Zürich", country: "CH", region: "eu" }),
  media: make(lk.SIPMediaConfig, {
    onlyListedCodecs: true,
    encryption: lk.SIPMediaEncryption.SIP_MEDIA_ENCRYPT_DISABLE,
    mediaTimeout: new Duration({ seconds: 15n }),
    dropAudioDuringDtmf: true,
  }),
  sipSourceCallId: "SCL_src",
  playRingtone: true,
  playDialtone: true,
}));
vector(lk.TransferSIPParticipantRequest, "dialtone", make(lk.TransferSIPParticipantRequest, {
  participantIdentity: "sip_+15550100", roomName: "r", transferTo: "sip:100@pbx.example.test", dialtone: lk.SIPDialtone.SIP_DIALTONE_UK,
}));
vector(lk.TransferSIPParticipantResponse, "busy", make(lk.TransferSIPParticipantResponse, {
  transferId: "TX_1",
  status: lk.SIPTransferStatus.STS_TRANSFER_FAILED,
  reason: lk.SIPTransferReason.STR_REJECTED,
  sipStatus: make(lk.SIPStatus, { code: lk.SIPStatusCode.SIP_STATUS_BUSY_HERE, status: "Busy Here" }),
}));

// ---------------------------------------------------------------------------------------------
// Schema of this package version for the closure of messages.txt.

const roots = readFileSync(join(contracts, "messages.txt"), "utf8")
  .split("\n")
  .map((line) => line.replace(/#.*/, "").trim())
  .filter((line) => line.length > 0 && !line.startsWith("source ") && !line.startsWith("namespace ") && !line.startsWith("skip "));
const skips = new Set(readFileSync(join(contracts, "messages.txt"), "utf8")
  .split("\n")
  .map((line) => line.replace(/#.*/, "").trim())
  .filter((line) => line.startsWith("skip "))
  .map((line) => line.slice(5).trim()));

const schema = { generator, messages: {}, enums: {}, missingMessages: [] };
const queue = [...roots];
const seen = new Set();

// A nested type brings its enclosing message along (the generated code nests it there).
const enqueueParents = (typeName) => {
  for (let parent = typeName.slice(0, typeName.lastIndexOf(".")); registry.has(parent); parent = parent.slice(0, parent.lastIndexOf("."))) {
    queue.push(parent);
  }
};
while (queue.length > 0) {
  const name = queue.shift();
  if (seen.has(name) || skips.has(name)) {
    continue;
  }

  seen.add(name);
  const type = registry.get(name);
  if (!type) {
    schema.missingMessages.push(name);
    continue;
  }

  enqueueParents(name);
  const fields = {};
  for (const field of type.fields.list()) {
    fields[field.no] = field.name;
    const target = field.kind === "map" ? field.V : field;
    if (target.kind === "message") {
      queue.push(target.T.typeName);
    } else if (target.kind === "enum") {
      const values = {};
      for (const value of target.T.values) {
        values[value.no] ??= value.name;
      }

      schema.enums[target.T.typeName] = values;
      enqueueParents(target.T.typeName);
    }
  }

  schema.messages[name] = fields;
}

schema.missingMessages.sort();
schema.messages = Object.fromEntries(Object.entries(schema.messages).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)));
schema.enums = Object.fromEntries(Object.entries(schema.enums).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)));

// ---------------------------------------------------------------------------------------------
// Write.

mkdirSync(output, { recursive: true });
for (const file of readdirSync(output)) {
  if (file.endsWith(".json")) {
    rmSync(join(output, file));
  }
}

const write = (file, value) => writeFileSync(join(output, file), JSON.stringify(value, null, 2) + "\n");
for (const [typeName, list] of [...vectors.entries()].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) {
  write(`${typeName.replace(/^livekit\./, "")}.json`, { type: typeName, generator, vectors: list });
}

write(`schema-${protocolVersion}.json`, schema);
const total = [...vectors.values()].reduce((sum, list) => sum + list.length, 0);
console.log(`${total} vectors of ${vectors.size} types; schema of ${Object.keys(schema.messages).length} messages written to ${output}`);

if (process.argv.includes("--coverage")) {
  for (const [message, fields] of Object.entries(schema.messages)) {
    const uncovered = Object.entries(fields).filter(([, field]) => !covered.has(`${message}.${field}`)).map(([no, field]) => `${field}=${no}`);
    if (uncovered.length > 0) {
      console.log(`${message}: ${uncovered.join(", ")}`);
    }
  }
}
