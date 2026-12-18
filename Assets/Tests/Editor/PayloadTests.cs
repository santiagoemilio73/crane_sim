using System.Collections.Generic;
using NUnit.Framework;
using Sim.Controllers;
using Sim.Controllers.Payload;
using UnityEngine;

namespace Sim.Tests.Editor {
    /// <summary>The Task 4 payload on the boat: the defaults reach the team's standoffs (mhseals_nav
    /// tasks/supply_drop.yaml: balls 1.5 m, water 3.0 m), mounts and launches are in the boat's ROS body
    /// frame, the dropper releases one ball per rising edge until its magazine is empty, and the water gun
    /// sprays only while commanded inside its timeout and lands droplets on a target.</summary>
    public sealed class PayloadTests {
        readonly List<GameObject> made = new List<GameObject>();

        GameObject Make(string name) {
            var go = new GameObject(name);
            made.Add(go);
            return go;
        }

        [TearDown]
        public void Clean() {
            foreach (GameObject go in made)
                if (go != null) Object.DestroyImmediate(go);
            made.Clear();
            foreach (PayloadBall ball in Object.FindObjectsByType<PayloadBall>(FindObjectsInactive.Include))
                Object.DestroyImmediate(ball.gameObject);
        }

        [Test]
        public void DefaultsReachTheTeamsStandoffs() {
            // drag-free and at launch height: the ball's chute is 0.55 m ahead of the hull centre, the nozzle 0.50 m
            float ball = PayloadGeometry.Range(PayloadFlags.BallSpeed, PayloadFlags.BallPitchDeg, 0f);
            float water = PayloadGeometry.Range(PayloadFlags.WaterSpeed, PayloadFlags.WaterPitchDeg, 0f);
            Assert.AreEqual(1.5f - PayloadFlags.BallMount.x, ball, 0.1f, "ball");
            Assert.AreEqual(3.0f - PayloadFlags.WaterMount.x, water, 0.15f, "water");
            Assert.IsNaN(PayloadGeometry.Range(1f, 0f, -1f), "a flat 1 m/s throw never climbs 1 m");
        }

        [Test]
        public void MountsAndLaunchesAreInTheRosBodyFrame() {
            Quaternion yawed = Quaternion.Euler(0f, 37f, 0f);
            Quaternion ros = RoboBoatRosFrame.Rotation(yawed);
            Vector3 origin = new Vector3(2f, 0.1f, -3f);
            AssertNear(origin + ros * Vector3.forward, PayloadGeometry.MountWorld(origin, yawed, new Vector3(1f, 0f, 0f)), "x is the bow");
            AssertNear(origin + ros * Vector3.left, PayloadGeometry.MountWorld(origin, yawed, new Vector3(0f, 1f, 0f)), "y is port");
            AssertNear(origin + Vector3.up, PayloadGeometry.MountWorld(origin, yawed, new Vector3(0f, 0f, 1f)), "z is up");
            AssertNear(ros * Vector3.forward * 2f, PayloadGeometry.LaunchVelocity(yawed, 2f, 0f, Vector3.zero), "level, along the bow");
            AssertNear(Vector3.up * 2f + Vector3.right, PayloadGeometry.LaunchVelocity(yawed, 2f, 90f, Vector3.right), "straight up, carried");
        }

        [Test]
        public void TheDropperReleasesOneBallPerRisingEdgeUntilEmpty() {
            GameObject boat = Make("boat");
            var dropper = boat.AddComponent<BallDropper>();
            dropper.Configure(boat.transform, 3, PayloadFlags.BallMount, 3.3f, 30f);
            var released = new List<PayloadBall>();
            dropper.Released += released.Add;

            Assert.IsNotNull(dropper.Command(1.0), "first pulse");
            Assert.IsNull(dropper.Command(1.0), "held high: no edge");
            Assert.IsNull(dropper.Command(0.0));
            Assert.IsNotNull(dropper.Command(0.8), "0.5 or more is on");
            dropper.Command(0.2);
            Assert.IsNotNull(dropper.Command(1.0), "third");
            dropper.Command(0.0);
            Assert.IsNull(dropper.Command(1.0), "the magazine is empty");
            Assert.AreEqual(0, dropper.Remaining);
            Assert.AreEqual(3, released.Count);

            PayloadBall ball = released[0];
            Assert.AreEqual(PayloadBall.Mass, ball.Body.mass, 1e-6f);
            AssertNear(PayloadGeometry.MountWorld(boat.transform.position, boat.transform.rotation, PayloadFlags.BallMount),
                ball.transform.position, "released at the chute");
            AssertNear(PayloadGeometry.LaunchVelocity(boat.transform.rotation, 3.3f, 30f, Vector3.zero),
                ball.Body.linearVelocity, "at the chute's speed and pitch");
        }

        [Test]
        public void TheWaterGunSpraysOnlyWhileCommandedWithinItsTimeout() {
            GameObject boat = Make("boat");
            var gun = boat.AddComponent<WaterGun>();
            gun.Configure(boat.transform, PayloadFlags.WaterMount, 6.5f, 18f, 40f, 1f);
            Assert.IsFalse(gun.On);
            gun.Step(0.5f);
            Assert.AreEqual(0, gun.Droplets, "off: nothing");

            gun.Command(1.0);
            for (int i = 0; i < 25; i++) gun.Step(0.02f);   // 0.5 s at 40/s
            Assert.IsTrue(gun.On);
            Assert.AreEqual(20, gun.Droplets, 1);
            for (int i = 0; i < 30; i++) gun.Step(0.02f);   // past the 1 s timeout without a command
            Assert.IsFalse(gun.On, "timed out");
            for (int i = 0; i < 200; i++) gun.Step(0.02f);
            Assert.AreEqual(0, gun.Droplets, "every droplet falls away");

            gun.Command(1.0);
            gun.Step(0.1f);
            gun.Command(0.0);
            Assert.IsFalse(gun.On, "0 turns it off at once");
        }

        [Test]
        public void WaterReachesABoardAtTheStandoff() {
            GameObject boat = Make("boat");
            var gun = boat.AddComponent<WaterGun>();
            gun.Configure(boat.transform, PayloadFlags.WaterMount, PayloadFlags.WaterSpeed, PayloadFlags.WaterPitchDeg, 40f, 1f);
            // a 1.2 m square board facing the bow, 2.5 m ahead of the nozzle (a 3.0 m standoff from the hull centre)
            GameObject board = GameObject.CreatePrimitive(PrimitiveType.Cube);
            made.Add(board);
            Quaternion ros = RoboBoatRosFrame.Rotation(boat.transform.rotation);
            board.transform.position = ros * Vector3.forward * 3.0f + Vector3.up * 0.2f;
            board.transform.rotation = ros;
            board.transform.localScale = new Vector3(1.2f, 1.2f, 0.1f);
            UnityEngine.Physics.SyncTransforms();
            for (int i = 0; i < 100; i++) {   // 2 s, the command refreshed every 0.2 s as a sender would
                if (i % 10 == 0) gun.Command(1.0);
                gun.Step(0.02f);
            }
            Assert.Greater(gun.Landed, 30, "most of 2 s of spray lands on the board");
            Assert.AreEqual(0, gun.Hits, "a plain board is not a target");
            // (spray on a real target, a hull's PayloadReceiver, is PayloadReceiverTests.SprayOnAHullRunsItsWaterClock)
        }

        static void AssertNear(Vector3 want, Vector3 got, string what) =>
            Assert.Less((want - got).magnitude, 1e-4f, $"{what}: want {want}, got {got}");
    }
}
