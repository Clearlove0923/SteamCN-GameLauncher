import asyncio
import unittest
from unittest.mock import patch
from datetime import datetime, timezone
from home_content.models import HomeContentEnvelope, HomeContent
import httpx
from home_content.game_source_registry import get_game_source_by_id
from home_content.providers.hoyoplay_json import HoYoPlayJsonProvider


class ReleaseTest(unittest.TestCase):
    def test_zenless_branch_isolated(self):
        async def check():
            options = get_game_source_by_id("zenless-zone-zero").provider_options
            branches = [
                {"game": {"id": "1Z8W5NHUQb", "biz": "hk4e_cn"}, "main": {"tag": "7.3.0"}},
                {"game": {"id": "x6znKlJ0xK", "biz": "nap_cn"}, "main": {"tag": "3.4.0"},
                 "pre_download": None},
            ]
            transport = httpx.MockTransport(lambda _: httpx.Response(
                200, json={"retcode": 0, "data": {"game_branches": branches}}))
            async with httpx.AsyncClient(transport=transport) as client:
                info = await HoYoPlayJsonProvider(client).fetch_release(options)
                self.assertEqual(info.version, "3.4.0")
                self.assertIsNone(info.pre_download_version)
        asyncio.run(check())

    def test_formal_branch_only(self):
        async def check():
            options = get_game_source_by_id("genshin-impact").provider_options
            game = {"game": {"id": "1Z8W5NHUQb", "biz": "hk4e_cn"},
                    "main": {"tag": "7.3.0"}, "pre_download": {"tag": "7.4.0"}}
            branches = [{"game": {"id": "other", "biz": "hk4e_global"}}, game]

            def respond(request):
                assert request.url.host == "hyp-api.mihoyo.com"
                return httpx.Response(200, json={"retcode": 0, "data": {"game_branches": branches}})

            async with httpx.AsyncClient(transport=httpx.MockTransport(respond)) as client:
                provider = HoYoPlayJsonProvider(client)
                self.assertEqual((await provider.fetch_release(options)).version, "7.3.0")
                branches.append(game)
                with self.assertRaises(ValueError):
                    await provider.fetch_release(options)
                del branches[1:]
                with self.assertRaises(ValueError):
                    await provider.fetch_release(options)
        asyncio.run(check())

    def test_concurrent_release_requests_share_metadata_only(self):
        from home_content.server.app import create_app
        from home_content.models import HomeUpdateInfo

        async def check():
            transport = httpx.ASGITransport(app=create_app())
            async with httpx.AsyncClient(transport=transport, base_url="http://fixture") as client:
                async def fetch(i):
                    response = await client.post("/v1/game-release", json={
                        "gameId": "genshin-impact", "requestId": str(i), "providerId": "game-release"})
                    response.raise_for_status()
                    return response.json()
                with patch.object(HoYoPlayJsonProvider, "fetch_release", return_value=HomeUpdateInfo(version="7.3.0")) as get:
                    rows = await asyncio.gather(*(fetch(i) for i in range(8)))
                    self.assertEqual(get.await_count, 1)
                    self.assertEqual([r["requestId"] for r in rows], list(map(str, range(8))))
                    self.assertEqual(len({r["fetchedAt"] for r in rows}), 1)
        asyncio.run(check())

    def test_pre_download_is_separate_and_optional(self):
        for pre in [None, {}, {"tag": "7.3.0"}, {"tag": "7.2.0"}, {"tag": "bad"}, "invalid"]:
            with self.subTest(pre=pre):
                info = sample(pre).content.update_info
                self.assertEqual(info.version, "7.3.0")
                self.assertIsNone(info.pre_download_version)
        self.assertEqual(sample({"tag": "7.10.0"}).content.update_info.pre_download_version, "7.10.0")


def sample(pre):
    async def check():
        options = get_game_source_by_id("genshin-impact").provider_options
        def respond(request):
            assert request.url.host == "hyp-api.mihoyo.com"
            return httpx.Response(200, json={"retcode": 0, "data": {"game_branches": [
                {"game": {"id": "1Z8W5NHUQb", "biz": "hk4e_cn"}, "main": {"tag": "7.3.0"},
                 "pre_download": pre}]}})
        async with httpx.AsyncClient(transport=httpx.MockTransport(respond)) as client:
            info = await HoYoPlayJsonProvider(client).fetch_release(options)
        return HomeContentEnvelope(request_id="fixture", provider_id="game-release",
            fetched_at=datetime.now(timezone.utc), content=HomeContent(update_info=info))
    return asyncio.run(check())


if __name__ == "__main__":
    print(sample({"tag": "7.4.0"}).model_dump_json(by_alias=True))
