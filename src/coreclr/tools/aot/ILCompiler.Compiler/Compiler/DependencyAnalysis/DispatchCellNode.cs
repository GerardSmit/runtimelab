// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;

using Internal.Text;
using Internal.TypeSystem;

using ILCompiler.DependencyAnalysisFramework;

namespace ILCompiler.DependencyAnalysis
{
    public sealed class DispatchCellNode : SortableDependencyNode, ISymbolDefinitionNode
    {
        private const int InvalidOffset = -1;
        internal const int MaxCellInfoLookupDistance = 100;

        private readonly MethodDesc _targetMethod;
        private readonly ISortableSymbolNode _callSiteIdentifier;
        private readonly int _callSiteIndex; // NAOT-LLVM: see "CorInfoImpl.GetDispatchCallSiteIndex"

        private int _offset;

        internal MethodDesc TargetMethod => _targetMethod;

        internal ISortableSymbolNode CallSiteIdentifier => _callSiteIdentifier;

        internal int CallSiteIndex => _callSiteIndex;

        public DispatchCellNode(MethodDesc targetMethod, ISortableSymbolNode callSiteIdentifier, int callSiteIndex = 0)
        {
            Debug.Assert(targetMethod.HasInstantiation || targetMethod.OwningType.IsInterface);
            Debug.Assert(!targetMethod.IsSharedByGenericInstantiations);
            _targetMethod = targetMethod;
            _callSiteIdentifier = callSiteIdentifier;
            _callSiteIndex = callSiteIndex;
            _offset = InvalidOffset;
        }

        public void AppendMangledName(NameMangler nameMangler, Utf8StringBuilder sb)
        {
            sb.Append(nameMangler.CompilationUnitPrefix)
                .Append("__DispatchCell_"u8)
                .Append(nameMangler.GetMangledMethodName(_targetMethod));

            if (_callSiteIdentifier is not null)
            {
                sb.Append('_');
                _callSiteIdentifier.AppendMangledName(nameMangler, sb);
            }

            if (_callSiteIndex != 0)
            {
                sb.Append("__site"u8).Append(_callSiteIndex);
            }
        }

        int ISymbolDefinitionNode.Offset
        {
            get
            {
                Debug.Assert(_offset != InvalidOffset);
                return _offset;
            }
        }

        int ISymbolNode.Offset => 0;

        public int Size
        {
            get
            {
                // The size of the dispatch cell is 2 * PointerSize:
                // a cached thisObj MethodTable, and a code pointer.
                return _targetMethod.Context.Target.PointerSize * 2;
            }
        }

        public void InitializeOffset(int offset)
        {
            Debug.Assert(_offset == InvalidOffset);
            _offset = offset;
        }

        protected override string GetName(NodeFactory factory) => this.GetMangledName(factory.NameMangler);

        public override bool StaticDependenciesAreComputed => true;

        public override IEnumerable<DependencyListEntry> GetStaticDependencies(NodeFactory factory)
        {
            if (_targetMethod.HasInstantiation)
            {
                return GvmDispatchCellInfoSectionNode.GetCellDependencies(factory, _targetMethod);
            }
            else
            {
                return InterfaceDispatchCellInfoSectionNode.GetCellDependencies(factory, _targetMethod);
            }
        }

        public override int ClassCode => -2023802120;

        public override int CompareToImpl(ISortableNode other, CompilerComparer comparer)
        {
            var otherCell = (DispatchCellNode)other;
            var compare = comparer.Compare(_targetMethod, otherCell._targetMethod);
            if (compare == 0)
                compare = comparer.Compare(_callSiteIdentifier, otherCell._callSiteIdentifier);
            return compare != 0 ? compare : _callSiteIndex.CompareTo(otherCell._callSiteIndex);
        }

        public bool RepresentsIndirectionCell => false;

        public override bool InterestingForDynamicDependencyAnalysis => false;
        public override bool HasDynamicDependencies => false;
        public override bool HasConditionalStaticDependencies => false;

        public override IEnumerable<CombinedDependencyListEntry> GetConditionalStaticDependencies(NodeFactory factory) => null;
        public override IEnumerable<CombinedDependencyListEntry> SearchDynamicDependencies(List<DependencyNodeCore<NodeFactory>> markedNodes, int firstNode, NodeFactory factory) => null;
    }

    internal sealed class DispatchCellInfoComparer : IComparer<DispatchCellNode>
    {
        private readonly CompilerComparer _comparer = CompilerComparer.Instance;

        public int Compare(DispatchCellNode x, DispatchCellNode y)
        {
            int result = _comparer.Compare(x.TargetMethod, y.TargetMethod);
            if (result == 0)
                result = _comparer.Compare(x.CallSiteIdentifier, y.CallSiteIdentifier);
            return result != 0 ? result : x.CallSiteIndex.CompareTo(y.CallSiteIndex);
        }
    }
}
