namespace CodeWalker.ModelViewer
{
    public sealed class ModelViewerSelectionController
    {
        public ModelViewerSession Session { get; private set; }
        public ModelViewerSelectionState CurrentSelection { get; private set; } = new ModelViewerSelectionState();

        public void Bind(ModelViewerSession session)
        {
            Session = session;
            CurrentSelection = session?.Selection ?? new ModelViewerSelectionState();
        }

        public ModelViewerSelectionState SelectNode(ModelViewerNode node)
        {
            CurrentSelection = new ModelViewerSelectionState
            {
                Summary = node?.DisplayName ?? Session?.FileName ?? "Nothing selected",
                PropertiesObject = node?.Source ?? Session?.SourceFile,
                FocusBounds = node?.FocusBounds ?? Session?.DocumentBounds ?? ModelViewerFocusBounds.Empty
            };
            return CurrentSelection;
        }

        public ModelViewerSelectionState SelectMesh(ModelViewerMeshItem mesh)
        {
            CurrentSelection = new ModelViewerSelectionState
            {
                Summary = mesh?.DisplayName ?? Session?.FileName ?? "Nothing selected",
                PropertiesObject = mesh?.PropertiesObject ?? Session?.SourceFile,
                FocusBounds = mesh?.FocusBounds ?? Session?.DocumentBounds ?? ModelViewerFocusBounds.Empty
            };
            return CurrentSelection;
        }

        public ModelViewerSelectionState SelectMaterial(ModelViewerMaterialItem material)
        {
            CurrentSelection = new ModelViewerSelectionState
            {
                Summary = material?.DisplayName ?? Session?.FileName ?? "Nothing selected",
                PropertiesObject = material?.PropertiesObject ?? Session?.SourceFile,
                FocusBounds = material?.FocusBounds ?? Session?.DocumentBounds ?? ModelViewerFocusBounds.Empty
            };
            return CurrentSelection;
        }

        public ModelViewerSelectionState SelectTexture(ModelViewerTextureItem texture)
        {
            CurrentSelection = new ModelViewerSelectionState
            {
                Summary = texture?.DisplayName ?? Session?.FileName ?? "Nothing selected",
                PropertiesObject = texture?.PropertiesObject ?? Session?.SourceFile,
                FocusBounds = Session?.DocumentBounds ?? ModelViewerFocusBounds.Empty
            };
            return CurrentSelection;
        }
    }
}
