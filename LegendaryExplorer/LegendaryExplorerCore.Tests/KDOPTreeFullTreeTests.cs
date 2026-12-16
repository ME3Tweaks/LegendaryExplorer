using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

/// <summary>
/// Tests for KDOPTreeBuilder.ToFullTree, the ME1/ME2 full-precision kDOPTree builder that static mesh
/// glTF imports use instead of the compact ME3+ tree. The engine format stores an explicit leaf flag,
/// child node indexes and full-precision bounds per node (see SerializingContainer.Serialize(ref kDOPNode):
/// 24 bytes of bounds + bool-serialized-as-int + 4 bytes of union = the 32 byte element size).
/// </summary>
[TestClass]
public class KDOPTreeFullTreeTests
{
    /// <summary>
    /// Builds a flat grid of <paramref name="cells"/>x<paramref name="cells"/> quads (2 triangles each, CCW from +Y up)
    /// as a triangle list plus the vertex positions the triangles reference.
    /// </summary>
    private static (kDOPCollisionTriangle[] Triangles, Vector3[] Vertices) BuildGrid(int cells)
    {
        int vertsPerSide = cells + 1;
        var vertices = new Vector3[vertsPerSide * vertsPerSide];
        for (int z = 0; z < vertsPerSide; z++)
        {
            for (int x = 0; x < vertsPerSide; x++)
            {
                vertices[z * vertsPerSide + x] = new Vector3(x * 10f, 0, z * 10f);
            }
        }
        var triangles = new List<kDOPCollisionTriangle>(cells * cells * 2);
        for (int z = 0; z < cells; z++)
        {
            for (int x = 0; x < cells; x++)
            {
                int v00 = z * vertsPerSide + x;
                int v10 = v00 + 1;
                int v01 = v00 + vertsPerSide;
                int v11 = v01 + 1;
                triangles.Add(new kDOPCollisionTriangle((ushort)v00, (ushort)v10, (ushort)v11, 0));
                triangles.Add(new kDOPCollisionTriangle((ushort)v00, (ushort)v11, (ushort)v01, 0));
            }
        }
        return (triangles.ToArray(), vertices);
    }

    [TestMethod]
    public void EmptyInputProducesEmptyTree()
    {
        var tree = KDOPTreeBuilder.ToFullTree([], []);
        Assert.IsNotNull(tree);
        Assert.AreEqual(0, tree.Nodes.Length);
        Assert.AreEqual(0, tree.Triangles.Length);
    }

    [TestMethod]
    public void TwoTrianglesProduceSingleLeaf()
    {
        var (tris, verts) = BuildGrid(1); // 1 quad = 2 triangles, under the leaf threshold
        var tree = KDOPTreeBuilder.ToFullTree(tris, verts);
        Assert.AreEqual(1, tree.Nodes.Length);
        Assert.IsTrue(tree.Nodes[0].bIsLeaf);
        Assert.AreEqual((ushort)2, tree.Nodes[0].u.NumTriangles);
        Assert.AreEqual((ushort)0, tree.Nodes[0].u.StartIndex);
        Assert.AreEqual(tris.Length, tree.Triangles.Length);
        for (int i = 0; i < tris.Length; i++)
        {
            AssertTriangleEquals(tris[i], tree.Triangles[i], i);
        }
    }

    [TestMethod]
    public void GridMeshTreeIsStructurallyValid()
    {
        const int cells = 8; // 128 triangles, well past the leaf threshold, forces recursive splitting
        var (tris, verts) = BuildGrid(cells);
        var tree = KDOPTreeBuilder.ToFullTree(tris, verts);

        // the builder reorders triangles while splitting (PartialSort), so the output is a permutation of the
        // input rather than a verbatim copy — the engine reads triangles through leaf ranges, so order carries
        // no meaning. What must hold: same count, and every input triangle present exactly once.
        Assert.AreEqual(tris.Length, tree.Triangles.Length);
        var expectedSorted = (kDOPCollisionTriangle[])tris.Clone();
        var actualSorted = (kDOPCollisionTriangle[])tree.Triangles.Clone();
        Array.Sort(expectedSorted, CompareTriangles);
        Array.Sort(actualSorted, CompareTriangles);
        for (int i = 0; i < expectedSorted.Length; i++)
        {
            AssertTriangleEquals(expectedSorted[i], actualSorted[i], i);
        }

        // every node is reachable from the root exactly once: no orphans, no cycles, children in range
        var visited = new bool[tree.Nodes.Length];
        var stack = new Stack<int>();
        stack.Push(0);
        while (stack.Count > 0)
        {
            int idx = stack.Pop();
            Assert.IsTrue(idx >= 0 && idx < tree.Nodes.Length, $"node index {idx} out of range");
            Assert.IsFalse(visited[idx], $"node {idx} visited twice; the node graph is not a tree");
            visited[idx] = true;
            var node = tree.Nodes[idx];
            if (node.bIsLeaf)
            {
                continue;
            }
            stack.Push(node.u.LeftNode);
            stack.Push(node.u.RightNode);
        }
        for (int i = 0; i < tree.Nodes.Length; i++)
        {
            Assert.IsTrue(visited[i], $"node {i} is unreachable from the root");
        }

        // leaves hold between 1 and LeafMaxTriangles triangles, their ranges stay in bounds, and together
        // they cover every triangle exactly once
        var coverage = new int[tris.Length];
        foreach (var node in tree.Nodes.Where(n => n.bIsLeaf))
        {
            Assert.IsTrue(node.u.NumTriangles is >= 1 and <= 4, $"leaf holds {node.u.NumTriangles} triangles");
            Assert.IsTrue((long)node.u.StartIndex + node.u.NumTriangles <= tris.Length, "leaf triangle range runs past the end of the array");
            for (int t = node.u.StartIndex; t < node.u.StartIndex + node.u.NumTriangles; t++)
            {
                coverage[t]++;
                foreach (int vertIndex in new[] { tree.Triangles[t].Vertex1, tree.Triangles[t].Vertex2, tree.Triangles[t].Vertex3 })
                {
                    var v = verts[vertIndex];
                    AssertContainsVertexWithin(v, node.BoundingVolume, $"leaf node triangle {t}");
                }
            }
        }
        CollectionAssert.AreEqual(Enumerable.Repeat(1, tris.Length).ToArray(), coverage, "leaves do not partition the triangle array exactly once");

        // internal node bounds must contain both children's bounds (bounds tighten monotonically down the tree)
        foreach (var node in tree.Nodes.Where(n => !n.bIsLeaf))
        {
            foreach (int childIdx in new[] { node.u.LeftNode, node.u.RightNode })
            {
                var child = tree.Nodes[childIdx];
                for (int axis = 0; axis < 3; axis++)
                {
                    Assert.IsTrue(child.BoundingVolume.Min[axis] >= node.BoundingVolume.Min[axis] - 1e-4f, "child min outside parent bounds");
                    Assert.IsTrue(child.BoundingVolume.Max[axis] <= node.BoundingVolume.Max[axis] + 1e-4f, "child max outside parent bounds");
                }
            }
        }

        // sanity: with 128 triangles we expect a split tree, not one giant leaf
        Assert.IsTrue(tree.Nodes.Length > 1, "tree did not split");
        Assert.IsTrue(tree.Nodes.Any(n => !n.bIsLeaf), "tree has no internal nodes");
    }

    [TestMethod]
    public void MoreThan65535TrianglesThrows()
    {
        // leaf nodes address triangles with a ushort StartIndex, so larger meshes cannot be represented
        var vertices = new[] { Vector3.Zero, new Vector3(1, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0) };
        var tris = new kDOPCollisionTriangle[65536];
        for (int i = 0; i < tris.Length; i++)
        {
            tris[i] = new kDOPCollisionTriangle(0, 1, 2, 0);
        }
        var ex = Assert.ThrowsExactly<Exception>(() => KDOPTreeBuilder.ToFullTree(tris, vertices));
        StringAssert.Contains(ex.Message, "65535");
    }

    private static int CompareTriangles(kDOPCollisionTriangle a, kDOPCollisionTriangle b)
    {
        int result = a.Vertex1.CompareTo(b.Vertex1);
        if (result != 0)
        {
            return result;
        }
        result = a.Vertex2.CompareTo(b.Vertex2);
        if (result != 0)
        {
            return result;
        }
        result = a.Vertex3.CompareTo(b.Vertex3);
        if (result != 0)
        {
            return result;
        }
        return a.MaterialIndex.CompareTo(b.MaterialIndex);
    }

    private static void AssertTriangleEquals(kDOPCollisionTriangle expected, kDOPCollisionTriangle actual, int index)
    {
        Assert.AreEqual(expected.Vertex1, actual.Vertex1, $"triangle {index} vertex 1");
        Assert.AreEqual(expected.Vertex2, actual.Vertex2, $"triangle {index} vertex 2");
        Assert.AreEqual(expected.Vertex3, actual.Vertex3, $"triangle {index} vertex 3");
        Assert.AreEqual(expected.MaterialIndex, actual.MaterialIndex, $"triangle {index} material index");
    }

    private static void AssertContainsVertexWithin(Vector3 v, kDOP bounds, string context)
    {
        const float tolerance = 1e-3f;
        Assert.IsTrue(v.X >= bounds.Min[0] - tolerance && v.X <= bounds.Max[0] + tolerance, $"{context}: X {v.X} outside [{bounds.Min[0]}, {bounds.Max[0]}]");
        Assert.IsTrue(v.Y >= bounds.Min[1] - tolerance && v.Y <= bounds.Max[1] + tolerance, $"{context}: Y {v.Y} outside [{bounds.Min[1]}, {bounds.Max[1]}]");
        Assert.IsTrue(v.Z >= bounds.Min[2] - tolerance && v.Z <= bounds.Max[2] + tolerance, $"{context}: Z {v.Z} outside [{bounds.Min[2]}, {bounds.Max[2]}]");
    }
}