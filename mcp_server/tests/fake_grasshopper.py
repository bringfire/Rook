"""A small stand-in for a Grasshopper canvas, so scripts written for Rhino can really run in a test."""

from __future__ import annotations

import contextlib
import decimal
import io
import sys
import types
import uuid


class _Type:
    def __init__(self, name):
        self.Name = name


class Goo:
    """One value on a wire."""

    IsValid = True

    def __init__(self, type_name, value):
        self._type, self.Value = type_name, value

    def GetType(self):
        return _Type(self._type)

    @property
    def Boundingbox(self):
        return None

    def __str__(self):
        return str(self.Value)


class _Data:
    def __init__(self, items, sizes=None):
        """sizes: how many of the items are in each branch, if there are several."""
        self.broken = False
        self.items, self.sizes = items, sizes or ([len(items)] if items else [])

    DataCount = property(lambda self: len(self.items))
    PathCount = property(lambda self: len(self.sizes))
    Paths = property(lambda self: ["{%d}" % n for n in range(len(self.sizes))])

    def Write(self, chunk):
        if self.broken:
            return False  # Grasshopper does not raise here
        value = lambda v: float(v) if isinstance(v, (int, float)) and not isinstance(v, bool) else v
        chunk.content = repr([self.sizes, [x and (x.GetType().Name, value(x.Value)) for x in self.items]])
        return True

    def AllData(self, skip_nulls):
        return [x for x in self.items if x is not None or not skip_nulls]

    def get_Branch(self, _index):
        return _Branch(self.items)


class _Chunk:
    """What Grasshopper saves of something."""

    content = ""

    def Serialize_Binary(self):
        return self.content.encode()


class _Branch(list):
    Count = property(len)


class Param:
    def __init__(self, owner, name, items=()):
        self.NickName, self.Sources, self.Recipients = name, _Branch(), _Branch()
        self.InstanceGuid = str(uuid.uuid4())
        self.VolatileData, self.type = _Data(list(items)), None  # type: what an input makes of a value, None for anything
        self.Attributes = types.SimpleNamespace(GetTopLevel=types.SimpleNamespace(DocObject=owner))


def _convert(goo, type_name):
    if type_name is None or goo is None or goo.GetType().Name == type_name:
        return goo
    try:
        return Goo(type_name, float(goo.Value))
    except ValueError:
        return None


class Obj:
    """A component, or (kind slider/toggle/panel) a floating parameter that is its own port."""

    def __init__(self, kind, nick, y=0.0, inputs=(), outputs=(), value=None):
        self.kind, self.NickName, self.Name, self.InstanceGuid = kind, nick, nick, str(uuid.uuid4())
        self.expired, self.dirty, self.Phase, self.errors = 0, False, "Blank", []
        self.on_solve = lambda: None  # what running this component does, for a component with side effects
        self.Attributes = types.SimpleNamespace(
            Bounds=types.SimpleNamespace(Bottom=y + 20), GetTopLevel=types.SimpleNamespace(DocObject=self)
        )
        if kind == "component":
            self.Params = types.SimpleNamespace(
                Input=[Param(self, n) for n in inputs], Output=[Param(self, n, items) for n, items in outputs]
            )
        else:
            self.Sources, self.Recipients, self.VolatileData = _Branch(), _Branch(), _Data([])
            self.Properties = types.SimpleNamespace(Multiline=True)
        if kind == "slider":
            self.Slider = types.SimpleNamespace(
                Value=decimal.Decimal(str(value)), Minimum=decimal.Decimal(0), Maximum=decimal.Decimal(100)
            )
        elif kind == "toggle":
            self.Value = value

    def GetType(self):
        return _Type({"slider": "GH_NumberSlider", "toggle": "GH_BooleanToggle", "panel": "GH_Panel"}.get(self.kind, "Component"))

    def SetSliderValue(self, value):
        """Like Grasshopper: limited to the range, and rounded on a whole-number slider."""
        value = min(max(value, self.Slider.Minimum), self.Slider.Maximum)
        self.Slider.Value = round(value) if getattr(self.Slider, "Type", None) == "int" else value

    def ExpireSolution(self, recompute):
        """Everything downstream has to run again too."""
        self.expired, self.dirty, self.Phase = self.expired + 1, True, "Blank"
        for param in self.Params.Output if self.kind == "component" else [self]:
            for target in param.Recipients:
                target.Attributes.GetTopLevel.DocObject.ExpireSolution(recompute)

    def RuntimeMessages(self, level):
        return self.errors if level == "error" else []

    def collect(self):
        """What arrives at the inputs: from the sources, else what is set in the input itself."""
        if self.kind == "panel":
            text = getattr(self, "UserText", "")
            self.VolatileData = _Data([Goo("GH_String", t) for t in ([text] if self.Properties.Multiline else text.split("\n"))])
        elif self.kind == "slider":
            if hasattr(self.Slider, "DecimalPlaces"):  # set by the skill: the slider rounds to it
                self.Slider.Value = round(self.Slider.Value, self.Slider.DecimalPlaces)
            self.VolatileData = _Data([Goo("GH_Number", float(self.Slider.Value))])
        for param in self.Params.Input if self.kind == "component" else ():
            if param.Sources:
                param.VolatileData = _Data([_convert(x, param.type) for q in param.Sources for x in q.VolatileData.items])
            elif isinstance(getattr(param, "PersistentData", None), _Data):
                param.VolatileData = param.PersistentData

    def port(self, side, index):
        return getattr(self.Params, side)[index] if self.kind == "component" else self


def wire(a, i, b, j):
    source, target = a.port("Output", i), b.port("Input", j)
    source.Recipients.append(target)
    target.Sources.append(source)


class Document:
    def __init__(self, document_id=None, runtime_id=0):
        self.DocumentID, self.RuntimeID, self.Enabled = document_id or str(uuid.uuid4()), runtime_id, True
        self.Objects, self.undo, self.solutions, self.solve_error, self.interrupted = [], [], [], None, False
        self.stuck = set()  # components Grasshopper refuses to remove
        self.UndoUtil = types.SimpleNamespace(
            RecordRemoveObjectEvent=lambda _name, objects: self.undo.append([o.InstanceGuid for o in objects])
        )

    ObjectCount = property(lambda self: len(self.Objects))

    def add(self, obj):
        self.Objects.append(obj)
        return obj

    def FindObject(self, guid, _top_level):
        return next((o for o in self.Objects if o.InstanceGuid == str(guid)), None)

    def RemoveObject(self, obj, _update):
        if obj.InstanceGuid in self.stuck:
            return False
        self.Objects.remove(obj)
        for other in self.Objects:
            for param in [*other.Params.Input, *other.Params.Output] if other.kind == "component" else [other]:
                for side in ("Sources", "Recipients"):
                    keep = [q for q in getattr(param, side) if q.Attributes.GetTopLevel.DocObject is not obj]
                    setattr(param, side, _Branch(keep))
        return True

    def NewSolution(self, expire_all):
        self.solutions.append(expire_all)
        if self.solve_error:
            error, self.solve_error = self.solve_error, None
            raise RuntimeError(error)
        for obj in sorted(self.Objects, key=lambda o: o.kind == "component"):
            obj.collect()
        for obj in [o for o in self.Objects if o.dirty or expire_all]:
            if self.interrupted:  # Esc: this and everything after it stays uncalculated
                break
            obj.dirty, obj.Phase = False, "Computed"
            obj.on_solve()


class Canvas:
    """What is open in Grasshopper: `document` is the active one, or None."""

    def __init__(self, document=None):
        self.documents = []  # all open ones
        self.sticky = {}  # what Rhino remembers between scripts
        self.document, self.solver_on = document, True

    @property
    def document(self):
        return self._document

    @document.setter
    def document(self, document):
        self._document = document
        if document is not None and document not in self.documents:
            self.documents.append(document)

    def run(self, code: str) -> str:
        """Run a script the way Rook's rhino_execute does and return what it printed."""

        class _List(list):
            Add = list.append

            def __class_getitem__(cls, _item):
                return cls

        geometry = types.ModuleType("Rhino.Geometry")
        geometry.BoundingBox = types.SimpleNamespace(
            Empty=types.SimpleNamespace(
                Union=lambda _b: None, Min=types.SimpleNamespace(X=0, Y=0, Z=0), Max=types.SimpleNamespace(X=1, Y=1, Z=1)
            )
        )
        geometry.AreaMassProperties = types.SimpleNamespace(Compute=lambda b: types.SimpleNamespace(Area=b.area))
        geometry.VolumeMassProperties = types.SimpleNamespace(Compute=lambda b: types.SimpleNamespace(Volume=b.area))
        rhino = types.ModuleType("Rhino")
        rhino.Geometry = geometry
        system = types.ModuleType("System")
        system.Guid, system.Decimal = str, lambda v: decimal.Decimal(str(v))
        system.Collections = types.SimpleNamespace(Generic=types.SimpleNamespace(List=_List))
        level = types.SimpleNamespace(Error="error", Warning="warning")
        grasshopper = types.ModuleType("Grasshopper")
        grasshopper.Instances = types.SimpleNamespace(
            ActiveCanvas=types.SimpleNamespace(Document=self.document), DocumentServer=list(self.documents)
        )
        grasshopper.Kernel = types.SimpleNamespace(
            GH_RuntimeMessageLevel=level,
            GH_Document=types.SimpleNamespace(EnableSolutions=self.solver_on),
            IGH_DocumentObject=object,
        )
        grasshopper.GUI = types.SimpleNamespace(
            Base=types.SimpleNamespace(GH_SliderAccuracy=types.SimpleNamespace(Integer="int", Float="float"))
        )
        clr = types.ModuleType("clr")
        clr.AddReference = lambda _name: None
        gh_io = types.ModuleType("GH_IO")
        gh_io.Serialization = types.SimpleNamespace(GH_LooseChunk=lambda name: _Chunk())
        context = types.ModuleType("scriptcontext")
        context.sticky = self.sticky
        fakes = {"GH_IO": gh_io, "scriptcontext": context, "clr": clr, "Grasshopper": grasshopper, "Rhino": rhino, "Rhino.Geometry": geometry, "System": system}
        before = {name: sys.modules.get(name) for name in fakes}
        sys.modules.update(fakes)
        printed = io.StringIO()
        try:
            with contextlib.redirect_stdout(printed):
                exec(compile(code, "inrhino", "exec"), {"__name__": "__main__"})
        finally:
            for name, module in before.items():
                if module is None:
                    del sys.modules[name]
                else:
                    sys.modules[name] = module
        return printed.getvalue()
