import { useEffect, useState } from "react";
import { AlertTriangle, ChevronDown, ChevronRight, Download, RefreshCw } from "lucide-react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { BloquesReservacionService } from "@/services/bloquesReservacionService";
import type { CruceSapResponse, EmpleadoCruceSap } from "@/interfaces/Api.interface";
import { generarExcelCruceSap } from "@/utils/avancePorBloqueExcel";

/**
 * Cruce de la plantilla de la app contra el archivo de roles de SAP (30-nov-2026).
 *
 * La sincronización con SAP no da de baja a nadie: quien sale de SAP sigue
 * activo en la app, conserva su turno, aparece como "no contestó" y pasa a la
 * cola. Aquí se listan y el Super Usuario los da de baja. La baja NO borra
 * nada (se puede reactivar) y solo aplica a quien de verdad ya no viene en SAP.
 */

const turno = (e: EmpleadoCruceSap) => {
  if (e.numeroBloque == null) return "Sin turno";
  const estado: Record<string, string> = {
    Asignado: "pendiente", Reservado: "ya capturó", Completado: "ya capturó",
    NoRespondio: "no respondió", Saltado: "saltado",
  };
  return `${e.esBloqueCola ? "Cola" : `Bloque ${e.numeroBloque}`} · ${estado[e.estadoTurno ?? ""] ?? e.estadoTurno ?? ""}`;
};

export const CruceSapPanel = ({ anio, onCambio }: { anio: number; onCambio?: () => void }) => {
  const [datos, setDatos] = useState<CruceSapResponse | null>(null);
  const [cargando, setCargando] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [abierto, setAbierto] = useState(false);
  const [verBajas, setVerBajas] = useState(false);
  const [seleccion, setSeleccion] = useState<Set<number>>(new Set());
  const [confirmando, setConfirmando] = useState(false);
  const [guardando, setGuardando] = useState(false);
  const [recarga, setRecarga] = useState(0);

  useEffect(() => {
    let cancelado = false;
    setCargando(true);
    setError(null);
    BloquesReservacionService.obtenerCruceSap(anio)
      .then((r) => { if (!cancelado) { setDatos(r); setSeleccion(new Set()); setConfirmando(false); } })
      .catch((e) => { if (!cancelado) setError(e instanceof Error ? e.message : "Error al cargar el cruce contra SAP"); })
      .finally(() => { if (!cancelado) setCargando(false); });
    return () => { cancelado = true; };
  }, [anio, recarga]);

  const cambiar = async (ids: number[], activar: boolean) => {
    try {
      setGuardando(true);
      const r = await BloquesReservacionService.cambiarEstatusCruceSap(ids, activar);
      toast.success(activar ? `${r.cambiados} empleado(s) reactivado(s)` : `${r.cambiados} empleado(s) dado(s) de baja`);
      if (r.omitidos.length > 0) toast.warning(`No se cambió a ${r.omitidos.length}: ${r.omitidos.slice(0, 3).join("; ")}`);
      setRecarga((n) => n + 1);
      onCambio?.();
    } catch (e) {
      toast.error(e instanceof Error ? e.message : "No se pudo cambiar el estatus");
    } finally {
      setGuardando(false);
      setConfirmando(false);
    }
  };

  if (cargando && !datos) return null;
  if (error) {
    return (
      <div className="bg-white border border-gray-200 rounded-lg p-4 text-sm text-gray-600">
        No se pudo cargar el cruce contra SAP: {error}
      </div>
    );
  }
  if (!datos) return null;

  const fuera = datos.activosFueraDeSap;
  const bajas = datos.desactivadosEnApp;
  const conTurno = fuera.filter((e) => e.numeroBloque != null).length;
  const todos = fuera.length > 0 && seleccion.size === fuera.length;

  const alternar = (id: number) =>
    setSeleccion((prev) => {
      const s = new Set(prev);
      if (s.has(id)) s.delete(id); else s.add(id);
      return s;
    });

  return (
    <div className={`bg-white border rounded-lg p-4 space-y-3 ${fuera.length > 0 ? "border-amber-300" : "border-gray-200"}`}>
      <div className="flex items-start justify-between gap-3 flex-wrap">
        <div>
          <h3 className="text-base font-semibold text-continental-black flex items-center gap-2">
            {fuera.length > 0 && <AlertTriangle size={16} className="text-amber-600" />}
            Personal activo que ya no viene en SAP: {fuera.length}
          </h3>
          <p className="text-sm text-gray-600 mt-1">
            Cruce contra el archivo de roles de SAP ({datos.nominasEnSap} nóminas) de los {datos.activosEnApp} sindicalizados
            activos en la app.{" "}
            {fuera.length > 0
              ? `${conTurno} de ellos tienen turno de captura ${anio}: no van a capturar y aparecen como pendientes o "no contestó".`
              : "Todos los activos vienen en SAP."}
          </p>
        </div>
        <div className="flex items-center gap-2">
          <Button variant="outline" className="h-9 flex items-center gap-2" onClick={() => setRecarga((n) => n + 1)} disabled={cargando}>
            <RefreshCw size={14} className={cargando ? "animate-spin" : ""} />
            <span>Actualizar</span>
          </Button>
          <Button variant="outline" className="h-9 flex items-center gap-2" onClick={() => generarExcelCruceSap(datos)}>
            <Download size={14} />
            <span>Excel</span>
          </Button>
        </div>
      </div>

      {!datos.sapConfiable && datos.aviso && (
        <div className="bg-red-50 border border-red-200 rounded-lg p-3 text-sm text-red-800">{datos.aviso}</div>
      )}

      {fuera.length > 0 && (
        <div>
          <button type="button" className="flex items-center gap-1 text-sm font-medium text-continental-black hover:underline" onClick={() => setAbierto((v) => !v)}>
            {abierto ? <ChevronDown size={14} /> : <ChevronRight size={14} />}
            Ver y dar de baja ({fuera.length})
          </button>

          {abierto && (
            <div className="mt-2 space-y-3">
              <div className="overflow-x-auto max-h-96 overflow-y-auto border border-gray-200 rounded">
                <table className="w-full text-sm">
                  <thead className="bg-gray-50 text-gray-600 text-left sticky top-0">
                    <tr>
                      <th className="px-2 py-1.5 w-8">
                        <input
                          type="checkbox"
                          aria-label="Seleccionar todos"
                          checked={todos}
                          onChange={() => setSeleccion(todos ? new Set() : new Set(fuera.map((e) => e.empleadoId)))}
                        />
                      </th>
                      <th className="px-2 py-1.5 font-medium">Nómina</th>
                      <th className="px-2 py-1.5 font-medium">Nombre</th>
                      <th className="px-2 py-1.5 font-medium">Área</th>
                      <th className="px-2 py-1.5 font-medium">Grupo</th>
                      <th className="px-2 py-1.5 font-medium">Turno {anio}</th>
                      <th className="px-2 py-1.5 font-medium text-right">Días capturados</th>
                      <th className="px-2 py-1.5 font-medium text-right">Días por la empresa</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-gray-100">
                    {fuera.map((e) => (
                      <tr key={e.empleadoId} className="hover:bg-gray-50">
                        <td className="px-2 py-1">
                          <input type="checkbox" aria-label={`Seleccionar ${e.nomina}`} checked={seleccion.has(e.empleadoId)} onChange={() => alternar(e.empleadoId)} />
                        </td>
                        <td className="px-2 py-1 tabular-nums">{e.nomina}</td>
                        <td className="px-2 py-1">{e.nombreCompleto}</td>
                        <td className="px-2 py-1">{e.nombreArea}</td>
                        <td className="px-2 py-1">{e.nombreGrupo}</td>
                        <td className="px-2 py-1">{turno(e)}</td>
                        <td className="px-2 py-1 text-right tabular-nums">{e.diasCapturados}</td>
                        <td className="px-2 py-1 text-right tabular-nums">{e.diasEmpresa}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>

              <div className="flex items-center justify-between gap-3 flex-wrap">
                <p className="text-xs text-gray-500 max-w-2xl">
                  Dar de baja no borra nada: conserva sus días e historial y se puede reactivar aquí mismo. El empleado deja de
                  aparecer en los bloques, ya no cuenta como pendiente ni pasa a la cola, y no detiene a sus compañeros.
                </p>
                {confirmando ? (
                  <div className="flex items-center gap-2">
                    <span className="text-sm text-gray-700">¿Dar de baja a {seleccion.size}?</span>
                    <Button variant="outline" className="h-9" onClick={() => setConfirmando(false)} disabled={guardando}>Cancelar</Button>
                    <Button variant="continental" className="h-9" onClick={() => cambiar([...seleccion], false)} disabled={guardando}>
                      {guardando ? "Guardando..." : "Sí, dar de baja"}
                    </Button>
                  </div>
                ) : (
                  <Button
                    variant="outline"
                    className="h-9 border-red-300 text-red-700 hover:bg-red-50"
                    disabled={seleccion.size === 0 || !datos.sapConfiable}
                    onClick={() => setConfirmando(true)}
                  >
                    Dar de baja seleccionados ({seleccion.size})
                  </Button>
                )}
              </div>
            </div>
          )}
        </div>
      )}

      {bajas.length > 0 && (
        <div>
          <button type="button" className="flex items-center gap-1 text-sm text-gray-700 hover:underline" onClick={() => setVerBajas((v) => !v)}>
            {verBajas ? <ChevronDown size={14} /> : <ChevronRight size={14} />}
            Dados de baja en la app ({bajas.length})
          </button>
          {verBajas && (
            <div className="mt-2 overflow-x-auto max-h-72 overflow-y-auto border border-gray-200 rounded">
              <table className="w-full text-sm">
                <thead className="bg-gray-50 text-gray-600 text-left sticky top-0">
                  <tr>
                    <th className="px-2 py-1.5 font-medium">Nómina</th>
                    <th className="px-2 py-1.5 font-medium">Nombre</th>
                    <th className="px-2 py-1.5 font-medium">Área</th>
                    <th className="px-2 py-1.5 font-medium">Grupo</th>
                    <th className="px-2 py-1.5 font-medium">Viene en SAP</th>
                    <th className="px-2 py-1.5 font-medium" />
                  </tr>
                </thead>
                <tbody className="divide-y divide-gray-100">
                  {bajas.map((e) => (
                    <tr key={e.empleadoId} className="hover:bg-gray-50">
                      <td className="px-2 py-1 tabular-nums">{e.nomina}</td>
                      <td className="px-2 py-1">{e.nombreCompleto}</td>
                      <td className="px-2 py-1">{e.nombreArea}</td>
                      <td className="px-2 py-1">{e.nombreGrupo}</td>
                      <td className="px-2 py-1">{e.enSap ? "Sí" : "No"}</td>
                      <td className="px-2 py-1 text-right">
                        <Button variant="outline" size="sm" onClick={() => cambiar([e.empleadoId], true)} disabled={guardando}>
                          Reactivar
                        </Button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
    </div>
  );
};

export default CruceSapPanel;
