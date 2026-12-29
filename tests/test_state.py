"""Persisted state must round-trip and stay compatible with the Rust files."""

from __future__ import annotations

import json

import pytest

from bot.state import (
    Giveaway,
    HoneypotState,
    JsonStore,
    ModerationState,
    StateError,
    TemporaryAction,
    TicketState,
    Warning,
)


@pytest.mark.asyncio
async def test_honeypot_state_round_trips(tmp_path):
    path = tmp_path / "honeypot-state.json"
    store: JsonStore[HoneypotState] = JsonStore(path, HoneypotState, "honeypot")
    await store.load()
    assert store.data.caught == 0

    async with store.lock:
        store.data.caught = 7
        store.data.panel_message_id = 1234
        await store.save()

    reloaded: JsonStore[HoneypotState] = JsonStore(path, HoneypotState, "honeypot")
    await reloaded.load()
    assert reloaded.data.caught == 7
    assert reloaded.data.panel_message_id == 1234
    assert json.loads(path.read_text()) == {"caught": 7, "panel_message_id": 1234}


@pytest.mark.asyncio
async def test_ticket_state_matches_rust_layout(tmp_path):
    path = tmp_path / "tickets-state.json"
    path.write_text(
        json.dumps(
            {
                "panel_message_id": 111,
                "open_tickets": [
                    {
                        "channel_id": 222,
                        "channel_name": "sample-ticket",
                        "opener_id": 333,
                        "opening_message_id": 444,
                    }
                ],
            }
        )
    )
    store: JsonStore[TicketState] = JsonStore(path, TicketState, "tickets")
    await store.load()
    assert store.data.panel_message_id == 111
    ticket = store.data.open_tickets[0]
    assert (ticket.channel_id, ticket.channel_name, ticket.opener_id) == (222, "sample-ticket", 333)
    assert ticket.opening_message_id == 444


@pytest.mark.asyncio
async def test_moderation_state_round_trips(tmp_path):
    path = tmp_path / "moderation-state.json"
    store: JsonStore[ModerationState] = JsonStore(path, ModerationState, "moderation")
    await store.load()

    async with store.lock:
        store.data.moderators.append(123)
        store.data.warns["5"] = [Warning(moderator_id=1, reason="spam", created_at=2)]
        store.data.temporary_actions.append(
            TemporaryAction(guild_id=1, user_id=5, kind="mute", expires_at=9)
        )
        store.data.giveaways.append(
            Giveaway(
                guild_id=1,
                channel_id=2,
                message_id=3,
                name="test",
                reward="prize",
                winners=1,
                ends_at=4,
                entrants=[5],
            )
        )
        await store.save()

    reloaded: JsonStore[ModerationState] = JsonStore(path, ModerationState, "moderation")
    await reloaded.load()
    assert reloaded.data.moderators == [123]
    assert reloaded.data.warns["5"][0].reason == "spam"
    assert reloaded.data.temporary_actions[0].kind == "mute"
    giveaway = reloaded.data.giveaways[0]
    assert giveaway.entrants == [5]
    assert giveaway.selected_winners is None
    assert giveaway.announcement_sent is False


@pytest.mark.asyncio
async def test_unknown_fields_are_ignored(tmp_path):
    path = tmp_path / "tickets-state.json"
    path.write_text(json.dumps({"panel_message_id": 1, "open_tickets": [], "future": True}))
    store: JsonStore[TicketState] = JsonStore(path, TicketState, "tickets")
    await store.load()
    assert store.data.panel_message_id == 1


@pytest.mark.asyncio
async def test_invalid_json_raises_state_error(tmp_path):
    path = tmp_path / "tickets-state.json"
    path.write_text("{not json")
    store = JsonStore(path, TicketState, "tickets")
    with pytest.raises(StateError):
        await store.load()


@pytest.mark.asyncio
async def test_writes_are_atomic_and_leave_no_temp_files(tmp_path):
    path = tmp_path / "nested" / "moderation-state.json"
    store: JsonStore[ModerationState] = JsonStore(path, ModerationState, "moderation")
    async with store.lock:
        await store.save()
    assert path.is_file()
    assert [item.name for item in path.parent.iterdir()] == ["moderation-state.json"]
