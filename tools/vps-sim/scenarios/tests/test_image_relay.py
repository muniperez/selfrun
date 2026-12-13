# SPDX-License-Identifier: MPL-2.0
import unittest

from scenarios import image_relay, registry, seed_deploy


class ImageRelayScenarioTests(unittest.TestCase):
    def test_docker_launch_output_accepts_full_or_abbreviated_container_ids(self):
        short_id = "0123456789ab"
        full_id = short_id + "c" * 52
        self.assertEqual(short_id, image_relay._reported_container_id("pulling image\n" + short_id + "\n"))
        self.assertEqual(full_id, image_relay._reported_container_id(full_id + "\n"))
        self.assertIsNone(image_relay._reported_container_id("docker launch failed"))

    def test_registered_scenario_keeps_the_seed_path_and_adds_real_relay_deploy(self):
        scenario = image_relay.build()
        names = [step.name for step in scenario.steps]
        self.assertIs(registry()["image-relay"], image_relay)
        self.assertEqual(names[:len(seed_deploy.STEPS) - 1],
                         [step.name for step in seed_deploy.STEPS if step.name != "deploy-app"])
        self.assertEqual(names[-2:], ["relay-minio", "relay-and-direct-deploy"])
        self.assertNotIn("deploy-app", names)

    def test_local_image_fixture_sets_transport_without_changing_source_default(self):
        source = seed_deploy.app_source("marker", "app-id", "app")
        self.assertIn(b"buildMode: source", source["selfrun.yml"])
        self.assertNotIn(b"imageTransport:", source["selfrun.yml"])

        relay = seed_deploy.app_source(
            "marker", "app-id", "app", build_mode="local", image_transport="relay")
        self.assertIn(b"buildMode: local", relay["selfrun.yml"])
        self.assertIn(b"imageTransport: relay", relay["selfrun.yml"])


if __name__ == "__main__":
    unittest.main()
