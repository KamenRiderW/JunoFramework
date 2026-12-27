using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ1001/PQ1002/PQ600/PQ601 共用的“业务代码”范围判断（与 CodeRules 一致）：
    /// <c>Assets/Scripts</c> 下排除生成代码、<c>Core/Diagnostics/</c>，以及
    /// 任意一层 <c>Editor/</c> 目录；<c>Dev/</c>、<c>Tests/</c> 只按根目录排除。
    ///
    /// PQ600/PQ601 的 <see cref="IsRuntimeBusinessCode"/> 更严格：<c>Dev/</c>、<c>Tests/</c> 也按任意一层排除。
    ///
    /// 路径按 D-01 归一化（Unity 传绝对路径、分隔符混用），生成代码判断复用 <see cref="GeneratedCodeRegistry"/>；
    /// <see cref="TryGetScopeRelativePath"/> 是两条规则共用的“相对路径 + 生成代码”入口，本类不重复实现路径归一化。
    /// 节点 handler 用 <see cref="GetBusinessCodeTrees"/>/<see cref="GetRuntimeBusinessCodeTrees"/> 在
    /// compilation 开始时预计算一次范围，避免每个节点重复归一化路径。
    /// </summary>
    internal static class AnalyzerScope
    {
        /// <summary>
        /// 取文件相对 <c>Assets/Scripts</c> 的路径（<c>/</c> 分隔）；文件不在 <c>Assets/Scripts</c> 下
        /// 或属于生成代码时返回 false。<see cref="IsBusinessCode"/> 和 <see cref="IsRuntimeBusinessCode"/> 的前两步共用这里。
        /// </summary>
        internal static bool TryGetScopeRelativePath(string filePath, out string relativePath)
        {
            relativePath = GeneratedCodeRegistry.GetScriptsRelativePath(filePath);
            return relativePath != null && !GeneratedCodeRegistry.IsGeneratedCode(filePath);
        }

        /// <summary>文件是否在 PQ1001/PQ1002 检查的业务代码范围内。</summary>
        internal static bool IsBusinessCode(string filePath)
        {
            if (!TryGetScopeRelativePath(filePath, out var relativePath))
            {
                return false;
            }

            var comparison = GeneratedCodeRegistry.PathComparison;
            if (HasPathSegment(relativePath, "Editor", comparison))
            {
                return false;
            }

            return !relativePath.StartsWith("Dev/", comparison)
                && !relativePath.StartsWith("Tests/", comparison)
                && !relativePath.StartsWith("Core/Diagnostics/", comparison);
        }

        /// <summary>
        /// 文件是否在 PQ600/PQ601 检查的**严格运行时业务代码**范围内：
        /// <c>Assets/Scripts</c> 下、非生成代码、<c>Core/Diagnostics/</c> 跳过，
        /// 且路径任意一段（不只看根目录）是 <c>Editor</c>/<c>Dev</c>/<c>Tests</c> 时跳过。
        /// 本方法独立于 <see cref="IsBusinessCode"/>：后者现在排除任意一层 <c>Editor/</c> 目录，与
        /// <c>CodeRules.IsBusinessPath</c> 对齐（PQ1001/PQ1002 只统一了 Editor 目录判定）；PQ600/PQ601
        /// 仍用本方法更严格的判定（<c>Dev/</c>/<c>Tests/</c> 也按任意一段排除）。
        /// </summary>
        internal static bool IsRuntimeBusinessCode(string filePath)
        {
            if (!TryGetScopeRelativePath(filePath, out var relativePath))
            {
                return false;
            }

            var comparison = GeneratedCodeRegistry.PathComparison;
            if (relativePath.StartsWith("Core/Diagnostics/", comparison))
            {
                return false;
            }

            return !HasPathSegment(relativePath, "Editor", comparison)
                && !HasPathSegment(relativePath, "Dev", comparison)
                && !HasPathSegment(relativePath, "Tests", comparison);
        }

        /// <summary>PQ1001/PQ1002 范围内、可以预计算后按 <see cref="SyntaxTree"/> 查表的源码树。</summary>
        internal static ImmutableHashSet<SyntaxTree> GetBusinessCodeTrees(Compilation compilation) =>
            GetTrees(compilation, IsBusinessCode);

        /// <summary>PQ600/PQ601 范围内、可以预计算后按 <see cref="SyntaxTree"/> 查表的源码树。</summary>
        internal static ImmutableHashSet<SyntaxTree> GetRuntimeBusinessCodeTrees(Compilation compilation) =>
            GetTrees(compilation, IsRuntimeBusinessCode);

        private static ImmutableHashSet<SyntaxTree> GetTrees(Compilation compilation, Func<string, bool> inScope)
        {
            var builder = ImmutableHashSet.CreateBuilder<SyntaxTree>();
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (inScope(tree.FilePath))
                {
                    builder.Add(tree);
                }
            }

            return builder.ToImmutable();
        }

        private static bool HasPathSegment(string relativePath, string segment, StringComparison comparison)
        {
            foreach (var part in relativePath.Split('/'))
            {
                if (part.Equals(segment, comparison))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
