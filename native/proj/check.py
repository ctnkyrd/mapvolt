"""Called by check.sh: makes the wrong database, and calls the library the way Mapvolt.Projection will."""
import ctypes, shutil, sys
from ctypes import POINTER, c_char_p, c_double, c_int, c_size_t, c_void_p


def decoy(good, wrong):
    import sqlite3  # only here: in the other call a broken libsqlite3 lies in the way on purpose
    shutil.copyfile(good, wrong)
    database = sqlite3.connect(wrong)
    changed = database.execute(  # TUREF / TM30 gets the central meridian of TM33
        "UPDATE projected_crs SET conversion_code = (SELECT conversion_code FROM projected_crs "
        "WHERE auth_name = 'EPSG' AND code = 5255) WHERE auth_name = 'EPSG' AND code = 5254"
    ).rowcount
    database.commit()
    assert changed == 1, "EPSG:5254 is not in proj.db"


class Info(ctypes.Structure):
    _fields_ = [("numbers", c_int * 3), ("release", c_char_p), ("version", c_char_p), ("searchpath", c_char_p),
                ("paths", c_void_p), ("path_count", c_size_t)]


def run(path, version):
    proj = ctypes.CDLL(path)
    def call(name, result, *arguments):
        function = getattr(proj, name)
        function.restype, function.argtypes = result, [type(a) for a in arguments]
        value = function(*arguments)
        assert result is not c_void_p or value, f"{name} returned nothing"
        return c_void_p(value) if result is c_void_p else value

    found = call("proj_info", Info).version.decode()
    assert found == version, f"proj_info says {found}, not {version}"
    context = call("proj_context_create", c_void_p)
    crs = [call("proj_create_from_database", c_void_p, context, c_char_p(b"EPSG"), c_char_p(code), c_int(3), c_int(0),
                c_void_p()) for code in (b"5252", b"5254")]  # 3 is PJ_CATEGORY_CRS
    factory = call("proj_create_operation_factory_context", c_void_p, context, c_char_p())
    found = call("proj_create_operations", c_void_p, context, crs[0], crs[1], factory)
    first = call("proj_list_get", c_void_p, context, found, c_int(0))
    east_first = call("proj_normalize_for_visualization", c_void_p, context, first)
    x, y, none, zero, one = c_double(31), c_double(39), POINTER(c_double)(), c_size_t(0), c_size_t(1)
    size = c_size_t(8)
    call("proj_trans_generic", c_size_t, east_first, c_int(1), ctypes.pointer(x), size, one, ctypes.pointer(y), size, one,
         none, zero, zero, none, zero, zero)
    # 31 E 39 N in TUREF / TM30, as ST_Transform of PostGIS gives it with PROJ 9.9.0.
    assert abs(x.value - 586627.328959) < 1e-3 and abs(y.value - 4318979.756420) < 1e-3, f"EPSG:5254 gives {x.value} {y.value}"
    epsg = call("proj_context_get_database_metadata", c_char_p, context, c_char_p(b"EPSG.VERSION"))
    print(f"PROJ {version}, EPSG data {epsg.decode()}, EPSG:5254 is right with a wrong proj.db in PROJ_DATA.")


{"decoy": decoy, "run": run}[sys.argv[1]](*sys.argv[2:])
