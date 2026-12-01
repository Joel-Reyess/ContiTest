/**
 * Excel del avance de la captura por bloque y por área, y del cruce de la
 * plantilla contra el archivo de roles de SAP (30-nov-2026).
 */
import * as XLSX from 'xlsx';
import { format } from 'date-fns';
import { es } from 'date-fns/locale';
import type { AvanceBloque, AvancePorBloqueResponse, CruceSapResponse, EmpleadoCruceSap } from '@/interfaces/Api.interface';

const fecha = (iso: string) => format(new Date(iso), 'dd/MM/yyyy HH:mm', { locale: es });
const nombreBloque = (b: AvanceBloque) => (b.esCola ? 'Cola' : `Bloque ${b.numeroBloque}`);

const descargar = (workbook: XLSX.WorkBook, nombre: string) => {
  const buffer = XLSX.write(workbook, { bookType: 'xlsx', type: 'array' });
  const blob = new Blob([buffer], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' });
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = nombre;
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  URL.revokeObjectURL(url);
};

export const generarExcelAvancePorBloque = (data: AvancePorBloqueResponse) => {
  const workbook = XLSX.utils.book_new();

  const porBloque = data.bloques.map((b) => ({
    'Bloque': nombreBloque(b),
    'Situación': b.situacion,
    'Inicio': fecha(b.fechaInicio),
    'Fin': fecha(b.fechaFin),
    'Empleados': b.total,
    'Capturaron': b.capturaron,
    '% capturado': b.porcentajeCapturado,
    'No capturaron en el bloque': b.pendientes + b.noRespondieron + b.saltados,
    'Pendientes': b.pendientes,
    'No respondieron': b.noRespondieron,
    'Saltados': b.saltados,
    'Ya capturaron después': b.capturaronDespues,
  }));
  const hojaBloques = XLSX.utils.json_to_sheet(porBloque);
  hojaBloques['!cols'] = [{ wch: 12 }, { wch: 12 }, { wch: 17 }, { wch: 17 }, { wch: 11 }, { wch: 11 }, { wch: 12 }, { wch: 26 }, { wch: 11 }, { wch: 16 }, { wch: 9 }, { wch: 22 }];
  XLSX.utils.book_append_sheet(workbook, hojaBloques, 'Por bloque');

  const porArea = data.bloques.flatMap((b) =>
    b.areas.map((a) => ({
      'Bloque': nombreBloque(b),
      'Situación': b.situacion,
      'Área': a.nombreArea,
      'Id área': a.areaId,
      'Empleados': a.total,
      'Capturaron': a.capturaron,
      '% capturado': a.porcentajeCapturado,
      'No capturaron en el bloque': a.pendientes + a.noRespondieron + a.saltados,
      'Pendientes': a.pendientes,
      'No respondieron': a.noRespondieron,
      'Saltados': a.saltados,
      'Ya capturaron después': a.capturaronDespues,
    }))
  );
  const hojaAreas = XLSX.utils.json_to_sheet(porArea);
  hojaAreas['!cols'] = [{ wch: 12 }, { wch: 12 }, { wch: 28 }, { wch: 8 }, { wch: 11 }, { wch: 11 }, { wch: 12 }, { wch: 26 }, { wch: 11 }, { wch: 16 }, { wch: 9 }, { wch: 22 }];
  XLSX.utils.book_append_sheet(workbook, hojaAreas, 'Por bloque y área');

  const faltantes = data.bloques.flatMap((b) =>
    b.areas.flatMap((a) =>
      a.faltantes.map((f) => ({
        'Bloque': nombreBloque(b),
        'Área': a.nombreArea,
        'Grupo': f.nombreGrupo,
        'Nómina': f.nomina,
        'Nombre': f.nombreCompleto,
        'Situación': f.situacion,
      }))
    )
  );
  const hojaFaltantes = XLSX.utils.json_to_sheet(
    faltantes.length > 0 ? faltantes : [{ 'Bloque': 'Nadie falta', 'Área': '', 'Grupo': '', 'Nómina': '', 'Nombre': '', 'Situación': '' }]
  );
  hojaFaltantes['!cols'] = [{ wch: 12 }, { wch: 28 }, { wch: 12 }, { wch: 12 }, { wch: 38 }, { wch: 34 }];
  XLSX.utils.book_append_sheet(workbook, hojaFaltantes, 'Quiénes no capturaron');

  descargar(workbook, `Avance_por_bloque_${data.anio}_${format(new Date(), 'yyyy-MM-dd_HH-mm')}.xlsx`);
};

const filaCruce = (e: EmpleadoCruceSap) => ({
  'Nómina': e.nomina,
  'Nombre': e.nombreCompleto,
  'Área': e.nombreArea,
  'Grupo': e.nombreGrupo,
  'Viene en SAP': e.enSap ? 'Sí' : 'No',
  'Bloque': e.numeroBloque == null ? 'Sin turno' : e.esBloqueCola ? `Cola (#${e.numeroBloque})` : e.numeroBloque,
  'Estado del turno': e.estadoTurno ?? '',
  'Días capturados': e.diasCapturados,
  'Días por la empresa': e.diasEmpresa,
});

export const generarExcelCruceSap = (data: CruceSapResponse) => {
  const workbook = XLSX.utils.book_new();
  const anchos = [{ wch: 12 }, { wch: 38 }, { wch: 26 }, { wch: 12 }, { wch: 13 }, { wch: 12 }, { wch: 16 }, { wch: 15 }, { wch: 18 }];
  const vacio = [{ 'Nómina': 'Ninguno', 'Nombre': '', 'Área': '', 'Grupo': '', 'Viene en SAP': '', 'Bloque': '', 'Estado del turno': '', 'Días capturados': '', 'Días por la empresa': '' }];

  const hojaFuera = XLSX.utils.json_to_sheet(data.activosFueraDeSap.length ? data.activosFueraDeSap.map(filaCruce) : vacio);
  hojaFuera['!cols'] = anchos;
  XLSX.utils.book_append_sheet(workbook, hojaFuera, 'Activos que no vienen en SAP');

  const hojaBajas = XLSX.utils.json_to_sheet(data.desactivadosEnApp.length ? data.desactivadosEnApp.map(filaCruce) : vacio);
  hojaBajas['!cols'] = anchos;
  XLSX.utils.book_append_sheet(workbook, hojaBajas, 'Dados de baja en la app');

  descargar(workbook, `Cruce_SAP_${data.anio}_${format(new Date(), 'yyyy-MM-dd_HH-mm')}.xlsx`);
};
