using System;
using System.Linq;
using NUnit.Framework;
using YC.Domain.Maps;

namespace YC.Tests.EditMode
{
    public sealed class MapPathSearchServiceTests
    {
        [Test]
        public void FindShortestPath_ReturnsDirectRouteWhenAvailable()
        {
            var service = CreatePathSearchService();

            var path = service.FindShortestPath("city-a", "mine-b");

            Assert.That(path.LocationIds, Is.EqualTo(new[] { "city-a", "mine-b" }));
            Assert.That(path.RouteIds, Is.EqualTo(new[] { "route-a-b" }));
        }

        [Test]
        public void FindShortestPath_ReturnsMultiStepRoute()
        {
            var service = CreatePathSearchService();

            var path = service.FindShortestPath("city-a", "harbor-c");

            Assert.That(path.LocationIds, Is.EqualTo(new[] { "city-a", "mine-b", "harbor-c" }));
            Assert.That(path.RouteIds, Is.EqualTo(new[] { "route-a-b", "route-b-c" }));
        }

        [Test]
        public void EnumerateSimplePaths_ReturnsPathsWithinStepLimit()
        {
            var mapQuery = new MapQueryService(StaticMapDefinitions.CreateFourPlayerMap());
            var service = new MapPathSearchService(mapQuery);

            var paths = service.EnumerateSimplePaths("D-01", "D-03", 2)
                .Select(path => string.Join(">", path.LocationIds) + "|" + string.Join(",", path.RouteIds))
                .ToArray();

            Assert.That(paths, Is.EquivalentTo(new[]
            {
                "D-01>A-03>D-03|D1,D1",
                "D-01>D-02>D-03|D1,D1",
                "D-01>D-02>D-03|D1,D2",
                "D-01>D-03|D1"
            }));
        }

        [Test]
        public void FindRoutes_ReturnsAllParallelRoutesBetweenLocations()
        {
            var mapQuery = new MapQueryService(StaticMapDefinitions.CreateFourPlayerMap());

            Assert.That(mapQuery.FindRoutes("D-02", "D-03").Select(r => r.RouteId), Is.EquivalentTo(new[] { "D1", "D2" }));
            Assert.That(mapQuery.FindRoutes("B-02", "C-01").Select(r => r.RouteId), Is.EquivalentTo(new[] { "B2", "C2" }));
            Assert.That(mapQuery.FindRoutes("A-01", "G-01").Select(r => r.RouteId), Is.EquivalentTo(new[] { "R1", "R2" }));
        }

        [Test]
        public void FindShortestPath_WhenLocationIsUnknown_Throws()
        {
            var service = CreatePathSearchService();

            Assert.That(() => service.FindShortestPath("missing", "city-a"), Throws.TypeOf<ArgumentException>());
        }

        private static MapPathSearchService CreatePathSearchService()
        {
            return new MapPathSearchService(new MapQueryService(StaticMapDefinitions.CreateThreePlayerPlaceholder()));
        }
    }
}
