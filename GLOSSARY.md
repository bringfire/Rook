# Rook

Rook connects design applications, AI assistants, and media providers.

## Language

### Designer work

**Creative output**
Work a designer creates, imports, or keeps through Rook, including models, definitions, images, videos, and exports. A result kept only in the RookVision Gallery still counts.

**Project history**
Records of how **Creative output** relates to its sources and revisions, including GH Media recipes, GraphRoots bake provenance, and Speckle publication history.

### RookVision

**Direct Google generation**
Image or video generation through the Gemini Developer API using the user's Google AI Studio API key. A Google model accessed through fal or Vertex AI is a separate provider choice.

**Provider preference**
The designer's saved choice of which provider Rook should try first when a request leaves the provider unspecified.

**Provider fallback**
Use of another configured provider for the same model, operation, and requested settings when the first provider is unavailable.

**Model replacement**
Substitution of a different model for a saved choice, such as moving a video recipe from Veo to Gemini Omni. This can change the result even when the **Effective provider** stays the same.

**Requested provider**
The provider specified by the designer or calling application. A request for a model alone can leave this unspecified.

**Effective provider**
The provider that handles a generation request. It can differ from the **Requested provider** when a fallback occurs.
