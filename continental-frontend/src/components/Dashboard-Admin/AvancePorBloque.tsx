import { useEffect, useMemo, useState } from "react";
import { Download, RefreshCw, ChevronDown, ChevronRight } from "lucide-react";
import { format } from "date-fns";
import { es } from "date-fns/locale";
import { Button } from "@/components/ui/button";
import { BloquesReservacionService } from "@/services/bloquesReservacionService";
import type { AvanceArea, AvanceBloque, AvancePorBloqueResponse } from "@/interfaces/Api.interface";
import { generarExcelAvancePorBloque } from "@/utils/avancePorBloqueExcel";

/**
 * Avance de la captura por número de bloque y por área (30-nov-2026).
 *
 * Responde "¿cómo va / cómo cerró el bloque 1?": cuántos capturaron, cuántos
 * no respondieron, el porcentaje y de qué áreas son. Los bloques se numeran
 * igual en todos los grupos, así que el bloque 1 de la planta son todos los
 * bloques #1. Cada bloque se cuenta como cerró ese bloque: quien no respondió
 * sigue contando ahí aunque ya esté en la cola. Sin personal dado de baja.
 */

// Colores de estado (siempre con su etiqueta y con la tabla de números al lado).
const SERIES = [
  { clave: "capturaron", etiqueta: "Capturaron", color: "#0aac23" },
  { clave: "pendientes", etiqueta: "Pendientes (su bloque sigue abierto)", color: "#8b95a3" },
  { clave: "noRespondieron", etiqueta: "No respondieron", color: "#dc3c3d" },
  { clave: "saltados", etiqueta: "Saltados", color: "#fbb315" },
] as const;

const fecha = (iso: string) => format(new Date(iso), "d-MMM HH:mm", { locale: es });
const faltan = (x: { pendientes: number; noRespondieron: number; saltados: number }) =>
  x.pendientes + x.noRespondieron + x.saltados;
const etiquetaBloque = (b: AvanceBloque) => (b.esCola ? "Bloque cola" : `Bloque ${b.numeroBloque}`);

const colorSituacion: Record<string, string> = {
  "Terminado": "bg-gray-100 text-gray-700 border-gray-300",
  "En curso": "bg-blue-50 text-blue-800 border-blue-300",
  "Por iniciar": "bg-amber-50 text-amber-800 border-amber-300",
};

export const AvancePorBloque = ({ anio, version = 0 }: { anio: number; version?: number }) => {
  const [datos, setDatos] = useState<AvancePorBloqueResponse | null>(null);
  const [cargando, setCargando] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [clave, setClave] = useState<string | null>(null);
  const [orden, setOrden] = useState<"area" | "faltan">("area");
  const [abiertas, setAbiertas] = useState<Set<number>>(new Set());
  const [recarga, setRecarga] = useState(0);

  useEffect(() => {
    let cancelado = false;
    setCargando(true);
    setError(null);
    BloquesReservacionService.obtenerAvancePorBloque(anio)
      .then((r) => { if (!cancelado) setDatos(r); })
      .catch((e) => { if (!cancelado) setError(e instanceof Error ? e.message : "Error al cargar el avance por bloque"); })
      .finally(() => { if (!cancelado) setCargando(false); });
    return () => { cancelado = true; };
  }, [anio, version, recarga]);

  const bloques = datos?.bloques ?? [];

  // Por omisión, el bloque que está corriendo; si ninguno, el último terminado.
  const bloque = useMemo(() => {
    if (bloques.length === 0) return null;
    const elegido = bloques.find((b) => b.clave === clave);
    if (elegido) return elegido;
    return (
      bloques.find((b) => b.situacion === "En curso" && !b.esCola) ??
      [...bloques].reverse().find((b) => b.situacion === "Terminado" && !b.esCola) ??
      bloques[0]
    );
  }, [bloques, clave]);

  // Dos áreas pueden llamarse igual (hay dos "Mtto. A"): se distinguen por id.
  const nombresRepetidos = useMemo(() => {
    const cuenta = new Map<string, number>();
    (bloque?.areas ?? []).forEach((a) => cuenta.set(a.nombreArea, (cuenta.get(a.nombreArea) ?? 0) + 1));
    return cuenta;
  }, [bloque]);
  const nombreArea = (a: AvanceArea) =>
    (nombresRepetidos.get(a.nombreArea) ?? 0) > 1 ? `${a.nombreArea} (id ${a.areaId})` : a.nombreArea || "Sin área";

  const areas = useMemo(() => {
    const lista = [...(bloque?.areas ?? [])];
    if (orden === "faltan") lista.sort((x, y) => faltan(y) - faltan(x) || x.nombreArea.localeCompare(y.nombreArea));
    return lista;
  }, [bloque, orden]);

  const mayorTotal = Math.max(1, ...areas.map((a) => a.total));

  const alternar = (areaId: number) =>
    setAbiertas((prev) => {
      const s = new Set(prev);
      if (s.has(areaId)) s.delete(areaId); else s.add(areaId);
      return s;
    });

  if (cargando && !datos) {
    return (
      <div className="bg-white border border-gray-200 rounded-lg p-6 text-center text-gray-600">
        Cargando avance por bloque {anio}...
      </div>
    );
  }
  if (error) {
    return (
      <div className="bg-white border border-gray-200 rounded-lg p-6 text-center text-gray-600">
        No se pudo cargar el avance por bloque de {anio}: {error}
      </div>
    );
  }
  if (!bloque) return null;

  const faltanBloque = faltan(bloque);

  return (
    <div className="bg-white border border-gray-200 rounded-lg p-4 space-y-4">
      {/* Encabezado y filtros en un solo renglón */}
      <div className="flex items-end justify-between gap-3 flex-wrap">
        <div>
          <h3 className="text-base font-semibold text-continental-black">Avance por bloque y área {anio}</h3>
          <p className="text-sm text-gray-600 mt-1">
            Cuántos capturaron y cuántos faltan en cada bloque, separados por área. No incluye personal dado de baja.
          </p>
        </div>
        <div className="flex items-end gap-2 flex-wrap">
          <label className="text-sm text-gray-700">
            <span className="block text-xs text-gray-500 mb-1">Bloque</span>
            <select
              className="h-9 rounded-md border border-gray-300 bg-white px-2 text-sm"
              value={bloque.clave}
              onChange={(e) => { setClave(e.target.value); setAbiertas(new Set()); }}
            >
              {bloques.map((b) => (
                <option key={b.clave} value={b.clave}>
                  {etiquetaBloque(b)} — {b.situacion} ({b.porcentajeCapturado}%)
                </option>
              ))}
            </select>
          </label>
          <label className="text-sm text-gray-700">
            <span className="block text-xs text-gray-500 mb-1">Ordenar por</span>
            <select
              className="h-9 rounded-md border border-gray-300 bg-white px-2 text-sm"
              value={orden}
              onChange={(e) => setOrden(e.target.value as "area" | "faltan")}
            >
              <option value="area">Área (A-Z)</option>
              <option value="faltan">Más faltantes primero</option>
            </select>
          </label>
          <Button variant="outline" className="h-9 flex items-center gap-2" onClick={() => setRecarga((n) => n + 1)} disabled={cargando}>
            <RefreshCw size={14} className={cargando ? "animate-spin" : ""} />
            <span>Actualizar</span>
          </Button>
          <Button variant="outline" className="h-9 flex items-center gap-2" onClick={() => datos && generarExcelAvancePorBloque(datos)}>
            <Download size={14} />
            <span>Excel</span>
          </Button>
        </div>
      </div>

      {/* Resumen del bloque elegido */}
      <div className="grid grid-cols-2 md:grid-cols-5 gap-3">
        <div className="p-3 rounded-lg border border-gray-200">
          <p className="text-xs text-gray-500">{etiquetaBloque(bloque)}</p>
          <span className={`inline-block mt-1 px-2 py-0.5 rounded border text-xs font-medium ${colorSituacion[bloque.situacion] ?? ""}`}>
            {bloque.situacion}
          </span>
          <p className="text-xs text-gray-500 mt-1">{fecha(bloque.fechaInicio)} → {fecha(bloque.fechaFin)}</p>
        </div>
        <div className="p-3 rounded-lg border border-gray-200">
          <p className="text-xs text-gray-500">Respondieron</p>
          <p className="text-2xl font-bold text-gray-900">{bloque.porcentajeCapturado}%</p>
          <p className="text-xs text-gray-500">{bloque.capturaron} de {bloque.total}</p>
        </div>
        <div className="p-3 rounded-lg border border-gray-200">
          <p className="text-xs text-gray-500">No capturaron en este bloque</p>
          <p className="text-2xl font-bold text-gray-900">{faltanBloque}</p>
          <p className="text-xs text-gray-500">de {bloque.total} empleados</p>
        </div>
        <div className="p-3 rounded-lg border border-gray-200">
          <p className="text-xs text-gray-500">No respondieron</p>
          <p className="text-2xl font-bold text-gray-900">{bloque.noRespondieron}</p>
          <p className="text-xs text-gray-500">
            {bloque.esCola ? "se les venció la cola" : "se les venció el bloque"}
            {bloque.capturaronDespues > 0 ? ` · ${bloque.capturaronDespues} ya capturaron después` : ""}
          </p>
        </div>
        <div className="p-3 rounded-lg border border-gray-200">
          <p className="text-xs text-gray-500">Pendientes / Saltados</p>
          <p className="text-2xl font-bold text-gray-900">{bloque.pendientes} / {bloque.saltados}</p>
          <p className="text-xs text-gray-500">su bloque sigue abierto</p>
        </div>
      </div>

      {/* Leyenda */}
      <div className="flex items-center gap-4 flex-wrap text-xs text-gray-700">
        {SERIES.map((s) => (
          <span key={s.clave} className="flex items-center gap-1.5">
            <span className="inline-block w-3 h-3 rounded-sm" style={{ backgroundColor: s.color }} />
            {s.etiqueta}
          </span>
        ))}
        <span className="text-gray-500">· El largo de la barra es el número de empleados del área en este bloque.</span>
      </div>

      {/* Una barra por área, con sus números al lado */}
      <div className="divide-y divide-gray-100">
        <div className="grid grid-cols-[minmax(9rem,14rem)_1fr_15rem] gap-3 pb-1 text-xs text-gray-500">
          <span>Área</span>
          <span>Empleados</span>
          <span className="text-right">Capturaron · No capturaron</span>
        </div>
        {areas.map((a) => {
          const abierta = abiertas.has(a.areaId);
          const hayFaltantes = a.faltantes.length > 0;
          return (
            <div key={a.areaId} className="py-1.5">
              <div className="grid grid-cols-[minmax(9rem,14rem)_1fr_15rem] gap-3 items-center">
                <button
                  type="button"
                  className={`flex items-center gap-1 text-left text-sm ${hayFaltantes ? "text-continental-black hover:underline" : "text-gray-700 cursor-default"}`}
                  onClick={() => hayFaltantes && alternar(a.areaId)}
                  title={hayFaltantes ? "Ver quiénes no capturaron" : "Todos capturaron en esta área"}
                >
                  {hayFaltantes ? (abierta ? <ChevronDown size={14} /> : <ChevronRight size={14} />) : <span className="inline-block w-[14px]" />}
                  <span className="truncate">{nombreArea(a)}</span>
                </button>

                <div className="flex h-4" style={{ width: `${Math.max(4, (a.total / mayorTotal) * 100)}%` }}>
                  {SERIES.filter((s) => a[s.clave] > 0).map((s, i, visibles) => (
                    <div
                      key={s.clave}
                      title={`${nombreArea(a)} — ${s.etiqueta}: ${a[s.clave]} de ${a.total}`}
                      className="h-full hover:opacity-80"
                      style={{
                        flexGrow: a[s.clave],
                        flexBasis: 0,
                        minWidth: 3,
                        backgroundColor: s.color,
                        marginLeft: i === 0 ? 0 : 2,
                        borderRadius: `${i === 0 ? 4 : 0}px ${i === visibles.length - 1 ? 4 : 0}px ${i === visibles.length - 1 ? 4 : 0}px ${i === 0 ? 4 : 0}px`,
                      }}
                    />
                  ))}
                </div>

                <div className="text-right text-sm text-gray-900 tabular-nums">
                  <span className="font-medium">{a.capturaron}/{a.total}</span>
                  <span className="text-gray-500"> ({a.porcentajeCapturado}%)</span>
                  <span className="text-gray-500"> · no capturaron {faltan(a)}</span>
                </div>
              </div>

              {abierta && (
                <div className="mt-2 ml-5 mb-1 overflow-x-auto">
                  <table className="text-xs text-gray-700">
                    <thead>
                      <tr className="text-gray-500 text-left">
                        <th className="pr-4 font-normal">Nómina</th>
                        <th className="pr-4 font-normal">Nombre</th>
                        <th className="pr-4 font-normal">Grupo</th>
                        <th className="font-normal">Situación</th>
                      </tr>
                    </thead>
                    <tbody>
                      {a.faltantes.map((f) => (
                        <tr key={`${f.nomina}-${f.nombreGrupo}`}>
                          <td className="pr-4 tabular-nums">{f.nomina}</td>
                          <td className="pr-4">{f.nombreCompleto}</td>
                          <td className="pr-4">{f.nombreGrupo}</td>
                          <td>{f.situacion}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          );
        })}
      </div>

      <p className="text-xs text-gray-500">
        Cada bloque se cuenta como cerró: quien no capturó en su bloque sale en rojo ahí aunque ya esté en la cola
        (al desplegar el área se ve quién ya capturó después). Consultado el{" "}
        {datos ? format(new Date(datos.fechaConsulta), "d-MMM-yyyy HH:mm", { locale: es }) : ""}.
      </p>
    </div>
  );
};

export default AvancePorBloque;
