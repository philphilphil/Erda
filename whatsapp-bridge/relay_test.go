package main

import (
	"testing"

	"go.mau.fi/whatsmeow/proto/waE2E"
	"go.mau.fi/whatsmeow/types"
	"google.golang.org/protobuf/proto"
)

func TestIsTextMessage(t *testing.T) {
	tests := []struct {
		name string
		msg  *waE2E.Message
		want bool
	}{
		{"nil", nil, false},
		{"empty", &waE2E.Message{}, false},
		{"conversation", &waE2E.Message{Conversation: proto.String("hi")}, true},
		{
			"extended text",
			&waE2E.Message{ExtendedTextMessage: &waE2E.ExtendedTextMessage{Text: proto.String("hi")}},
			true,
		},
		{
			"image (not text)",
			&waE2E.Message{ImageMessage: &waE2E.ImageMessage{Caption: proto.String("cap")}},
			false,
		},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := isTextMessage(tt.msg); got != tt.want {
				t.Errorf("isTextMessage() = %v, want %v", got, tt.want)
			}
		})
	}
}

func TestTextBody(t *testing.T) {
	tests := []struct {
		name string
		msg  *waE2E.Message
		want string
	}{
		{"empty", &waE2E.Message{}, ""},
		{"conversation", &waE2E.Message{Conversation: proto.String("hello")}, "hello"},
		{
			"extended text",
			&waE2E.Message{ExtendedTextMessage: &waE2E.ExtendedTextMessage{Text: proto.String("world")}},
			"world",
		},
		{
			"conversation wins over extended text",
			&waE2E.Message{
				Conversation:        proto.String("primary"),
				ExtendedTextMessage: &waE2E.ExtendedTextMessage{Text: proto.String("secondary")},
			},
			"primary",
		},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := textBody(tt.msg); got != tt.want {
				t.Errorf("textBody() = %q, want %q", got, tt.want)
			}
		})
	}
}

func TestExtensionForMime(t *testing.T) {
	tests := []struct {
		mime string
		want string
	}{
		{"audio/ogg", ".ogg"},
		{"audio/ogg; codecs=opus", ".ogg"}, // parameters are stripped
		{"AUDIO/OGG", ".ogg"},              // case-insensitive
		{"audio/mpeg", ".mp3"},
		{"audio/mp4", ".m4a"},
		{"image/jpeg", ".jpg"},
		{"image/png", ".png"},
		{"image/webp", ".webp"},
		{"audio/unknown-codec", ".ogg"}, // audio/* family fallback
		{"image/unknown", ".jpg"},       // image/* family fallback
		{"application/pdf", ".bin"},     // last-resort fallback
		{"", ".bin"},
	}
	for _, tt := range tests {
		t.Run(tt.mime, func(t *testing.T) {
			if got := extensionForMime(tt.mime); got != tt.want {
				t.Errorf("extensionForMime(%q) = %q, want %q", tt.mime, got, tt.want)
			}
		})
	}
}

// relayDecision is what keeps Erda's own WhatsApp output from coming back as the owner's input, which
// would let a model reply such as "send 1234" approve a mail draft.
func TestRelayDecision(t *testing.T) {
	const owner = "4915112345678"
	const erda = "4917099999999"
	ownerPN := types.NewJID(owner, types.DefaultUserServer)
	erdaPN := types.NewJID(erda, types.DefaultUserServer)
	ownerLID := types.NewJID("123456789", types.HiddenUserServer)

	tests := []struct {
		name     string
		src      types.MessageSource
		senderPN types.JID
		owner    string
		self     string
		want     bool
	}{
		{"owner writes to Erda", types.MessageSource{Sender: ownerPN, Chat: ownerPN}, ownerPN, owner, erda, true},
		{"owner via LID resolved to PN", types.MessageSource{Sender: ownerLID, Chat: ownerLID}, ownerPN, owner, erda, true},
		{"unpaired bridge still relays the owner", types.MessageSource{Sender: ownerPN}, ownerPN, owner, "", true},
		{"Erda's own message echoed back", types.MessageSource{Sender: erdaPN, Chat: ownerPN, IsFromMe: true}, erdaPN, owner, erda, false},
		{"own message even if it claims the owner as sender", types.MessageSource{Sender: ownerPN, Chat: ownerPN, IsFromMe: true}, ownerPN, owner, erda, false},
		{"bridge linked to the owner's own account", types.MessageSource{Sender: ownerPN, Chat: ownerPN}, ownerPN, owner, owner, false},
		{"stranger", types.MessageSource{Sender: erdaPN}, erdaPN, owner, "4916000000000", false},
		{"group message from the owner", types.MessageSource{Sender: ownerPN, IsGroup: true}, ownerPN, owner, erda, false},
		{"no owner configured", types.MessageSource{Sender: ownerPN}, ownerPN, "", erda, false},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got, reason := relayDecision(tt.src, tt.senderPN, tt.owner, tt.self)
			if got != tt.want {
				t.Errorf("relayDecision() = %v (%s), want %v", got, reason, tt.want)
			}
			if !got && reason == "" {
				t.Errorf("a dropped message needs a reason")
			}
		})
	}
}
