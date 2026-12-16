import { useEffect, useState } from "react";
import { AlertTriangle, ChevronDown, ChevronRight, RefreshCw } from "lucide-react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import useAuth from "@/hooks/useAuth";
import { UserRole } from "@/interfaces/User.interface";
import { fechasInvertidasSapService, type FechaInvertidaSap } from "@/services/fechasInvertidasSapService";
import { BuscadorTabla, coincideBusqueda } from "./BuscadorTabla";

/**
 * Permisos del archivo de SAP guardados con el día y el mes invertidos (2-dic-2026).
 *
 * Hasta el arreglo del 31-jul-2026 la carga leía "12/01/2026" (12 de enero) como
 * 1 de diciembre. Lo que se cargó antes se quedó así y sigue pintando su letra
 * (V, S, incapacidad) en el mes equivocado. Aquí se listan y el superusuario los
 * regresa a su fecha.
 *
 * 3-dic-2026: antes se escondía si no había ninguno o si la consulta fallaba, y
 * vivía dentro del avance de la captura (que solo sale con bloques generados).
 * El superusuario no podía distinguir "no hay" de "no cargó". Ahora va arriba de
 * la pestaña General de Vacaciones y siempre dice en qué quedó la revisión.
 */

const dia = (iso: string) => {
  const [a, m, d] = iso.slice(0, 10).split("-");
  return `${d}/${m}/${a}`;
};
const rango = (desde: string, hasta: string) => (desde === hasta ? dia(desde) : `${dia(desde)} al ${dia(hasta)}`);

export const FechasInvertidasSapPanel = ({ onCambio }: { onCambio?: () => void }) => {
  const { hasRole } = useAuth();
  const esSuperUsuario = hasRole(UserRole.SUPER_ADMIN);
  const [registros, setRegistros] = useState<FechaInvertidaSap[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [cargando, setCargando] = useState(false);
  const [abierto, setAbierto] = useState(false);
  const [seleccion, setSeleccion] = useState<Set<number>>(new Set());
  const [busqueda, setBusqueda] = useState("");
  const [confirmando, setConfirmando] = useState(false);
  const [guardando, setGuardando] = useState(false);
  const [recarga, setRecarga] = useState(0);

  useEffect(() => {
    if (!esSuperUsuario) return;
    let cancelado = false;
    setCargando(true);
    setError(null);
    fechasInvertidasSapService.listar()
      .then((r) => {
        if (cancelado) return;
        setRegistros(r.registros);
        // De entrada solo se marcan los de confianza alta; el resto se revisa en SAP.
        setSeleccion(new Set(r.registros.filter((x) => x.confianza === "Alta").map((x) => x.id)));
        setConfirmando(false);
      })
      .catch((e) => {
        if (cancelado) return;
        setRegistros(null);
        setError(e instanceof Error ? e.message : "No se pudo hacer la revisión");
      })
      .finally(() => { if (!cancelado) setCargando(false); });
    return () => { cancelado = true; };
  }, [esSuperUsuario, recarga]);

  if (!esSuperUsuario) return null;

  const actualizar = (
    <Button variant="outline" className="h-9 flex items-center gap-2" onClick={() => setRecarga((n) => n + 1)} disabled={cargando}>
      <RefreshCw size={14} className={cargando ? "animate-spin" : ""} />
      <span>Actualizar</span>
    </Button>
  );

  // Sin registros que corregir (o sin poder revisar): una sola línea que dice por qué.
  if (!registros || registros.length === 0) {
    const texto = cargando
      ? "Revisando permisos de SAP con el día y el mes invertidos..."
      : error
        ? `No se pudo revisar si hay permisos de SAP con el día y el mes invertidos: ${error}`
        : registros
          ? "Permisos de SAP con el día y el mes invertidos: ninguno. No hay fechas que corregir."
          : "Permisos de SAP con el día y el mes invertidos: sin revisar.";
    return (
      <div className={`bg-white border rounded-lg px-4 py-2 flex items-center justify-between gap-3 flex-wrap ${error ? "border-red-200" : "border-gray-200"}`}>
        <p className={`text-sm ${error ? "text-red-700" : "text-gray-600"}`}>{texto}</p>
        {actualizar}
      </div>
    );
  }

  // Con búsqueda, la tabla, "seleccionar todos" y el botón de corregir se
  // limitan a lo que se ve: corregir nunca toca renglones escondidos.
  const visibles = registros.filter((r) =>
    coincideBusqueda(busqueda, r.nomina, r.nombre, r.nombreArea, r.nombreGrupo, r.clase));
  const elegidos = visibles.filter((r) => seleccion.has(r.id)).map((r) => r.id);
  const todos = visibles.length > 0 && elegidos.length === visibles.length;
  const alternar = (id: number) =>
    setSeleccion((prev) => {
      const s = new Set(prev);
      if (s.has(id)) s.delete(id); else s.add(id);
      return s;
    });

  const corregir = async () => {
    try {
      setGuardando(true);
      const r = await fechasInvertidasSapService.corregir(elegidos);
      toast.success(`${r.corregidos} fecha(s) corregida(s)` + (r.duplicadosQuitados ? ` y ${r.duplicadosQuitados} repetido(s) quitado(s)` : ""));
      if (r.omitidos.length > 0) toast.warning(`No se cambió a ${r.omitidos.length}: ${r.omitidos.slice(0, 2).join("; ")}`);
      setRecarga((n) => n + 1);
      onCambio?.();
    } catch (e) {
      toast.error(e instanceof Error ? e.message : "No se pudieron corregir las fechas");
    } finally {
      setGuardando(false);
      setConfirmando(false);
    }
  };

  return (
    <div className="bg-white border border-amber-300 rounded-lg p-4 space-y-3">
      <div className="flex items-start justify-between gap-3 flex-wrap">
        <div>
          <h3 className="text-base font-semibold text-continental-black flex items-center gap-2">
            <AlertTriangle size={16} className="text-amber-600" />
            Permisos de SAP con el día y el mes invertidos: {registros.length}
          </h3>
          <p className="text-sm text-gray-600 mt-1 max-w-3xl">
            Son registros del archivo de SAP que se guardaron con la fecha al revés (un 12 de enero quedó como 1 de
            diciembre) y por eso aparece una V, una S o una incapacidad en un día que no corresponde.
          </p>
        </div>
        {actualizar}
      </div>

      <button type="button" className="flex items-center gap-1 text-sm font-medium text-continental-black hover:underline" onClick={() => setAbierto((v) => !v)}>
        {abierto ? <ChevronDown size={14} /> : <ChevronRight size={14} />}
        Ver y corregir ({registros.length})
      </button>

      {abierto && (
        <div className="space-y-3">
          <div className="flex items-center gap-3 flex-wrap">
            <BuscadorTabla valor={busqueda} onCambio={setBusqueda} />
            {busqueda && (
              <span className="text-xs text-gray-500">
                {visibles.length} de {registros.length} registro(s)
              </span>
            )}
          </div>
          <div className="overflow-x-auto max-h-96 overflow-y-auto border border-gray-200 rounded">
            <table className="w-full text-sm">
              <thead className="bg-gray-50 text-gray-600 text-left sticky top-0">
                <tr>
                  <th className="px-2 py-1.5 w-8">
                    <input
                      type="checkbox"
                      aria-label="Seleccionar todos"
                      checked={todos}
                      onChange={() =>
                        setSeleccion((prev) => {
                          const s = new Set(prev);
                          visibles.forEach((r) => (todos ? s.delete(r.id) : s.add(r.id)));
                          return s;
                        })
                      }
                    />
                  </th>
                  <th className="px-2 py-1.5 font-medium">Nómina</th>
                  <th className="px-2 py-1.5 font-medium">Nombre</th>
                  <th className="px-2 py-1.5 font-medium">Área / grupo</th>
                  <th className="px-2 py-1.5 font-medium">Clase</th>
                  <th className="px-2 py-1.5 font-medium">Como está hoy</th>
                  <th className="px-2 py-1.5 font-medium">Fecha correcta</th>
                  <th className="px-2 py-1.5 font-medium">Se cargó</th>
                  <th className="px-2 py-1.5 font-medium">Qué tan seguro</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-gray-100">
                {visibles.length === 0 && (
                  <tr>
                    <td colSpan={9} className="px-2 py-3 text-center text-gray-500">Nadie coincide con «{busqueda}».</td>
                  </tr>
                )}
                {visibles.map((r) => (
                  <tr key={r.id} className="hover:bg-gray-50 align-top">
                    <td className="px-2 py-1">
                      <input type="checkbox" aria-label={`Seleccionar ${r.nomina}`} checked={seleccion.has(r.id)} onChange={() => alternar(r.id)} />
                    </td>
                    <td className="px-2 py-1 tabular-nums">{r.nomina}</td>
                    <td className="px-2 py-1">{r.nombre}</td>
                    <td className="px-2 py-1">{[r.nombreArea, r.nombreGrupo].filter(Boolean).join(" · ")}</td>
                    <td className="px-2 py-1">{r.clase}</td>
                    <td className="px-2 py-1 tabular-nums">{rango(r.desdeGuardada, r.hastaGuardada)}</td>
                    <td className="px-2 py-1 tabular-nums font-medium">{rango(r.desdeProbable, r.hastaProbable)}</td>
                    <td className="px-2 py-1 tabular-nums">{dia(r.fechaCarga)}</td>
                    <td className="px-2 py-1">
                      <span className={r.confianza === "Alta" ? "font-medium text-continental-black" : "font-medium text-amber-700"}>{r.confianza}</span>
                      <span className="block text-xs text-gray-500">{r.motivo}</span>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>

          <div className="flex items-center justify-between gap-3 flex-wrap">
            <p className="text-xs text-gray-500 max-w-2xl">
              Corregir mueve el registro a la fecha correcta y deja nota de la fecha anterior. Si ya existe el mismo
              registro con la fecha correcta, se quita el repetido. Los que dicen «Revisar en SAP» vienen sin marcar:
              confirma la fecha en SAP antes de corregirlos.
            </p>
            {confirmando ? (
              <div className="flex items-center gap-2">
                <span className="text-sm text-gray-700">¿Corregir la fecha de {elegidos.length}?</span>
                <Button variant="outline" className="h-9" onClick={() => setConfirmando(false)} disabled={guardando}>Cancelar</Button>
                <Button variant="continental" className="h-9" onClick={corregir} disabled={guardando}>
                  {guardando ? "Guardando..." : "Sí, corregir"}
                </Button>
              </div>
            ) : (
              <Button variant="outline" className="h-9" disabled={elegidos.length === 0} onClick={() => setConfirmando(true)}>
                Corregir fecha de los seleccionados ({elegidos.length})
              </Button>
            )}
          </div>
        </div>
      )}
    </div>
  );
};

export default FechasInvertidasSapPanel;
