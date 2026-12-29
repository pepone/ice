// Copyright (c) ZeroC, Inc.

#include "Current.h"
#include "Connection.h"
#include "Ice/ObjectAdapter.h"
#include "ObjectAdapter.h"
#include "Util.h"

#include <array>

using namespace std;
using namespace IcePy;

namespace
{
    // The Python objects used to create each Ice.Current. We look them up only once, and hold on to them.
    struct CurrentTypes
    {
        PyTypeObject* currentType{nullptr};
        PyObject* normal{nullptr};
        PyObject* nonmutating{nullptr};
        PyObject* idempotent{nullptr};

        // The interned names of the attributes, in the order of the fields of Ice.Current.
        array<PyObject*, 9> names{};
    };

    // Returns nullptr with a Python exception set if the lookup fails. The caller must hold the GIL.
    const CurrentTypes* getCurrentTypes()
    {
        static CurrentTypes types;
        if (!types.currentType)
        {
            CurrentTypes t;

            constexpr array<const char*, 9> names =
                {"adapter", "con", "id", "facet", "operation", "mode", "ctx", "requestId", "encoding"};
            for (size_t i = 0; i < names.size(); ++i)
            {
                t.names[i] = PyUnicode_InternFromString(names[i]);
                if (!t.names[i])
                {
                    return nullptr;
                }
            }

            PyObject* operationModeType{lookupType("Ice.OperationMode")};
            assert(operationModeType);
            t.normal = getAttr(operationModeType, "Normal", false);
            t.nonmutating = getAttr(operationModeType, "Nonmutating", false);
            t.idempotent = getAttr(operationModeType, "Idempotent", false);
            assert(t.normal && t.nonmutating && t.idempotent);

            PyObject* currentType{lookupType("Ice.Current")};
            assert(currentType);
            t.currentType = reinterpret_cast<PyTypeObject*>(Py_NewRef(currentType));

            types = t;
        }
        return &types;
    }
}

PyObject*
IcePy::createCurrent(const Ice::Current& current)
{
    const CurrentTypes* types{getCurrentTypes()};
    if (!types)
    {
        return nullptr;
    }

    PyObjectHandle ctx{PyDict_New()};
    if (!ctx.get() || !contextToDictionary(current.ctx, ctx.get()))
    {
        return nullptr;
    }

    PyObject* mode{nullptr};
    switch (current.mode)
    {
        case Ice::OperationMode::Normal:
            mode = types->normal;
            break;
#include "Ice/PushDisableDeprecatedWarnings.h"
        case Ice::OperationMode::Nonmutating:
#include "Ice/PopDisableWarnings.h"
            mode = types->nonmutating;
            break;
        case Ice::OperationMode::Idempotent:
            mode = types->idempotent;
            break;
    }
    assert(mode);

    // The values of the fields, in the same order as the names in CurrentTypes.
    array<PyObjectHandle, 9> values{
        PyObjectHandle{wrapObjectAdapter(current.adapter)},
        PyObjectHandle{
            current.con ? createConnection(current.con, current.adapter->getCommunicator()) : Py_NewRef(Py_None)},
        PyObjectHandle{createIdentity(current.id)},
        PyObjectHandle{createString(current.facet)},
        PyObjectHandle{createString(current.operation)},
        PyObjectHandle{Py_NewRef(mode)},
        ctx,
        PyObjectHandle{PyLong_FromLong(current.requestId)},
        PyObjectHandle{createEncodingVersion(current.encoding)}};

    PyObjectHandle result{types->currentType->tp_alloc(types->currentType, 0)};
    if (!result.get())
    {
        return nullptr;
    }

    // Ice.Current is a frozen dataclass. We set its fields like its generated __init__ method does.
    for (size_t i = 0; i < values.size(); ++i)
    {
        if (!values[i].get() || PyObject_GenericSetAttr(result.get(), types->names[i], values[i].get()) < 0)
        {
            return nullptr;
        }
    }
    return result.release();
}
