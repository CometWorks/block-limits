"""The block search of the config editor: Quasar's agent asks the plugin's
ConfigLookups handler for the [Lookup("blocks")] field LimitRule.BlockList.
The probe runs the same search on the server."""

from __future__ import annotations


def lookup(game, query: str) -> list[str]:
    reply = game.a.probe("lookup", query)
    assert reply.startswith("Probe lookup: "), reply
    return reply.removeprefix("Probe lookup: ").split()


def test_type_id_matching_the_query_comes_first(game):
    values = lookup(game, "Reactor")
    assert values[0] == "Reactor"
    assert {"LargeBlockLargeGenerator", "SmallBlockSmallGenerator"} <= set(values)


def test_finds_pair_names_and_subtypes(game):
    values = lookup(game, "timer")
    assert {"TimerBlock", "TimerBlockLarge", "TimerBlockSmall"} <= set(values)


def test_no_match(game):
    assert lookup(game, "NoSuchBlockAnywhere") == []

